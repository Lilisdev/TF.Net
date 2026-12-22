//! All session, lobby and match bookkeeping, behind one lock. Handlers never block or await.

use crate::config::Config;
use crate::features::Features;
use crate::ids;
use crate::keys::ServerKey;
use crate::limits::{Prefix, Window};
use crate::proto::{bad, error_message, fail, valid_name, Code, Fail, Fields, CLIENT_TYPES};
use serde_json::{json, Map, Value};
use std::collections::HashMap;
use std::sync::{Arc, Mutex, MutexGuard};
use std::time::Instant;
use tokio::sync::{mpsc, watch};

/// The hub's side of one connection: its outbox and its close signal. Only the hub holds it, so
/// dropping it (or firing `close`) ends the connection even when the outbox is full.
#[derive(Debug)]
pub struct Link {
    pub tx: mpsc::Sender<String>,
    pub close: watch::Sender<bool>,
}

impl Link {
    pub fn close(&self) {
        self.close.send_replace(true);
    }
}

pub type SessionId = u64;

/// The game a device runs; matches only group devices with all three equal (§4.1).
#[derive(Clone, Debug, PartialEq, Eq, Hash)]
pub struct GameTriple {
    pub id: String,
    pub version: String,
    pub build: String,
}

#[derive(Clone, Debug)]
pub struct Player {
    pub player_id: String,
    pub name: String,
}

/// The TF.Net versions this server speaks (§4.1, §14).
pub const TFNET_VERSIONS: [u32; 1] = [1];

pub struct Session {
    pub secret: String,
    /// The version picked at `hello`; lobbies and matches only group equal versions (§14).
    pub tfnet: u32,
    /// The client asked for `direct` (or for every feature) in `hello.features` (§4.1, §8.1).
    pub wants_direct: bool,
    /// Generation of the attached connection; messages from older connections are ignored.
    pub conn: u64,
    pub link: Option<Link>,
    pub detached_at: Option<Instant>,
    pub challenge: [u8; 32],
    pub game: GameTriple,
    pub prefix: Prefix,
    pub player: Option<Player>,
    pub lobby: Option<String>,
    pub queued: bool,
    pub list_window: Window,
    pub leaderboard_window: Window,
    pub code_window: Window,
    pub relay_window: Window,
    pub turn_window: Window,
}

pub struct Hub {
    pub next_session: SessionId,
    pub next_conn: u64,
    pub sessions: HashMap<SessionId, Session>,
    pub by_secret: HashMap<String, SessionId>,
    pub by_player: HashMap<String, SessionId>,
    pub code_tries_by_prefix: HashMap<Prefix, Window>,
    /// Live sessions per address prefix, for `max_sessions_per_prefix`.
    pub sessions_by_prefix: HashMap<Prefix, usize>,
    pub lobbies: HashMap<String, crate::lobby::Lobby>,
    pub matches: HashMap<String, crate::matches::Match>,
    /// Report token → (match, expiry) (§10). Tokens outlive the match: reports come after it.
    pub report_tokens: HashMap<String, (String, Instant)>,
    pub ratings: crate::ratings::Ratings,
    pub queue: Vec<crate::queues::QueueEntry>,
    /// Matches that ended recently: messages about them are ignored (§7.1).
    pub ended_matches: HashMap<String, Instant>,
    /// Set when the request being handled got its answer, so that `handle` answers the rest with `ok`.
    answered: bool,
}

pub struct Shared {
    pub cfg: Arc<Config>,
    pub key: ServerKey,
    pub features: Features,
    pub hub: Mutex<Hub>,
    /// None when the relay is off or failed to start.
    pub relay: Option<RelayHandle>,
    pub reports_dir: std::path::PathBuf,
    /// Open WebSocket connections, `hello` or not, under `limits.max_connections`.
    pub connections: Arc<tokio::sync::Semaphore>,
}

pub struct RelayHandle {
    pub table: Arc<Mutex<crate::relay::RelayTable>>,
    /// `relay.ticket.udp`.
    pub public: String,
}

/// Context a handler gets: the request `id` to echo as `re`, and the sender.
#[derive(Clone, Copy)]
pub struct Req {
    pub sid: SessionId,
    pub id: Option<u32>,
}

impl Shared {
    pub fn lock(&self) -> MutexGuard<'_, Hub> {
        self.hub.lock().unwrap_or_else(|p| p.into_inner())
    }

    /// The `ws` URL of the capabilities, also signed in `welcome.proof` (§3, §4.1).
    pub fn public_ws(&self) -> String {
        self.cfg.public_ws()
    }

    /// Handles the first message of a connection. On success returns (session, connection generation);
    /// on failure returns the `error` to send before closing.
    pub fn hello(&self, msg: &Value, prefix: Prefix, link: Link) -> Result<(SessionId, u64), Value> {
        let obj = msg.as_object().expect("session passes objects only");
        let re = obj.get("id").and_then(Value::as_u64).filter(|n| *n <= u32::MAX as u64).map(|n| n as u32);
        let refuse = |code: Code, message: &str| error_message(re, code, message);
        if obj.get("type").and_then(Value::as_str) != Some("hello") {
            return Err(refuse(Code::BadMessage, "the first message must be hello"));
        }
        let f = Fields(obj);
        let versions = match f.get("tfnet") {
            Some(Value::Array(v)) if !v.is_empty() && v.iter().all(|n| n.as_u64().is_some_and(|n| n >= 1)) => v,
            _ => return Err(refuse(Code::BadMessage, "tfnet must list versions")),
        };
        // The highest version both sides speak.
        let Some(tfnet) =
            TFNET_VERSIONS.iter().copied().filter(|t| versions.iter().any(|v| v.as_u64() == Some(*t as u64))).max()
        else {
            return Err(refuse(Code::VersionUnsupported, "no common tfnet version"));
        };
        let nonce = match f.str("nonce", 64).ok().and_then(ids::b64_decode_canonical) {
            Some(n) if n.len() == 32 => n,
            _ => return Err(refuse(Code::BadMessage, "nonce is 32 bytes in base64url")),
        };
        let game = match f.get("game").and_then(Value::as_object).map(Fields) {
            Some(g) => match (g.str("id", 64), g.str("version", 32), g.str("build", 128)) {
                (Ok(id), Ok(version), Ok(build)) => {
                    GameTriple { id: id.to_string(), version: version.to_string(), build: build.to_string() }
                }
                _ => return Err(refuse(Code::BadMessage, "game needs id, version and build")),
            },
            None => return Err(refuse(Code::BadMessage, "game needs id, version and build")),
        };
        if !self.cfg.games.is_empty()
            && !self.cfg.games.iter().any(|g| g.id == game.id && g.versions.contains(&game.version))
        {
            return Err(refuse(Code::GameUnsupported, "game or version not offered here"));
        }
        let asked: Option<Vec<&str>> = match f.get("features") {
            None | Some(Value::Null) => None,
            Some(Value::Array(a)) => Some(a.iter().filter_map(Value::as_str).collect()),
            Some(_) => return Err(refuse(Code::BadMessage, "features must be a list")),
        };
        let resume = match f.opt_str("resume", 64) {
            Ok(r) => r,
            Err(_) => return Err(refuse(Code::BadMessage, "resume must be a session string or null")),
        };
        let features: Vec<&str> =
            self.features.names_on().into_iter().filter(|n| asked.as_ref().is_none_or(|a| a.contains(n))).collect();
        let wants_direct = asked.as_ref().is_none_or(|a| a.contains(&"direct"));

        let mut hub = self.lock();
        hub.next_conn += 1;
        let conn = hub.next_conn;
        let resumed = resume
            .and_then(|r| hub.by_secret.get(r).copied())
            .filter(|sid| hub.sessions.get(sid).is_some_and(|s| s.game == game && s.tfnet == tfnet));
        let sid = match resumed {
            Some(sid) => {
                let secret = ids::b64(&ids::random_bytes::<32>());
                let s = hub.sessions.get_mut(&sid).expect("by_secret points at a session");
                if let Some(old) = s.link.take() {
                    let replaced = error_message(None, Code::Replaced, "this session resumed on another connection");
                    let _ = old.tx.try_send(replaced.to_string());
                    old.close();
                }
                let old_secret = std::mem::replace(&mut s.secret, secret.clone());
                let old_prefix = std::mem::replace(&mut s.prefix, prefix);
                s.conn = conn;
                s.wants_direct = wants_direct;
                s.link = Some(link);
                s.detached_at = None;
                s.challenge = ids::random_bytes::<32>();
                hub.by_secret.remove(&old_secret);
                hub.uncount_prefix(old_prefix);
                *hub.sessions_by_prefix.entry(prefix).or_default() += 1;
                hub.by_secret.insert(secret, sid);
                tracing::debug!(session = sid, "session resumed");
                sid
            }
            None => {
                let per_prefix = hub.sessions_by_prefix.get(&prefix).copied().unwrap_or(0);
                if hub.sessions.len() >= self.cfg.limits.max_sessions
                    || per_prefix >= self.cfg.limits.max_sessions_per_prefix
                {
                    return Err(refuse(Code::Busy, "too many sessions"));
                }
                hub.next_session += 1;
                let sid = hub.next_session;
                let secret = ids::b64(&ids::random_bytes::<32>());
                hub.by_secret.insert(secret.clone(), sid);
                *hub.sessions_by_prefix.entry(prefix).or_default() += 1;
                hub.sessions.insert(
                    sid,
                    Session {
                        secret,
                        tfnet,
                        wants_direct,
                        conn,
                        link: Some(link),
                        detached_at: None,
                        challenge: ids::random_bytes::<32>(),
                        game,
                        prefix,
                        player: None,
                        lobby: None,
                        queued: false,
                        list_window: Window::new(),
                        leaderboard_window: Window::new(),
                        code_window: Window::new(),
                        relay_window: Window::new(),
                        turn_window: Window::new(),
                    },
                );
                tracing::debug!(session = sid, "session opened");
                sid
            }
        };
        let s = &hub.sessions[&sid];
        let proof = self.key.server_proof(&nonce, &self.public_ws());
        let mut welcome = json!({
            "type": "welcome", "tfnet": tfnet, "session": s.secret, "challenge": ids::b64(&s.challenge),
            "heartbeat_s": self.cfg.timers.heartbeat.as_secs().max(1), "resume_s": self.cfg.timers.resume.as_secs(),
            "features": features, "key": ids::b64(&self.key.public), "proof": ids::b64(&proof),
        });
        if let Some(re) = re {
            welcome["re"] = json!(re);
        }
        hub.send(sid, welcome);
        if resumed.is_some() {
            self.after_resume(&mut hub, sid);
        }
        Ok((sid, conn))
    }

    /// A message from an attached connection.
    pub fn handle(&self, sid: SessionId, conn: u64, msg: Value) {
        let mut hub = self.lock();
        if hub.sessions.get(&sid).map(|s| s.conn) != Some(conn) {
            return;
        }
        let Value::Object(obj) = msg else { return };
        let id = match obj.get("id") {
            None => None,
            Some(v) => match v.as_u64() {
                Some(n) if n <= u32::MAX as u64 => Some(n as u32),
                _ => {
                    hub.send(sid, error_message(None, Code::BadMessage, "id must be a uint32"));
                    return;
                }
            },
        };
        let req = Req { sid, id };
        hub.answered = false;
        let result = match obj.get("type").and_then(Value::as_str) {
            None => Err(bad("missing type")),
            Some(t) if !CLIENT_TYPES.contains(&t) => fail(Code::UnknownType, "unknown message type"),
            Some(t) => self.dispatch(&mut hub, req, t, &obj),
        };
        match result {
            Err(e) => hub.send(sid, e.to_json(id)),
            // Every request with an id gets exactly one answer (§2): `ok` when nothing else answered it.
            Ok(()) if !hub.answered => hub.ok(req),
            Ok(()) => {}
        }
    }

    fn dispatch(&self, hub: &mut Hub, req: Req, kind: &str, obj: &Map<String, Value>) -> Result<(), Fail> {
        let f = Fields(obj);
        match kind {
            "hello" => fail(Code::WrongState, "hello was already accepted"),
            other => self.dispatch_feature(hub, req, other, &f),
        }
    }

    /// `identify` (§4.2): proves a player with a P-256 signature over this session's challenge.
    /// The state table (§7.1) already limits it to `idle`.
    pub(crate) fn identify(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let key = ids::b64_decode(f.str("key", 128)?).ok_or_else(|| bad("key is not base64url"))?;
        let signature = ids::b64_decode(f.str("signature", 128)?).ok_or_else(|| bad("signature is not base64url"))?;
        let name = f.str("name", 16)?;
        if !valid_name(name) {
            return Err(bad("name must be 1 to 16 printable characters"));
        }
        let session = hub.session(req.sid)?;
        let Some(player_id) =
            crate::keys::verify_identify(&self.key.server_id_bytes, &session.challenge, &key, &signature)
        else {
            return fail(Code::BadSignature, "signature does not verify");
        };
        let current = session.player.as_ref().map(|p| p.player_id.clone());
        if current.as_deref().is_some_and(|c| c != player_id) {
            return fail(Code::WrongState, "a session proves one identity; only the same one again");
        }
        if let Some(old) = hub.by_player.get(&player_id).copied().filter(|old| *old != req.sid) {
            hub.send(old, error_message(None, Code::Replaced, "a newer session identified as this player"));
            self.release_session(hub, old);
        }
        hub.by_player.insert(player_id.clone(), req.sid);
        let s = hub.sessions.get_mut(&req.sid).expect("checked above");
        s.player = Some(Player { player_id: player_id.clone(), name: name.to_string() });
        tracing::debug!(session = req.sid, "player identified");
        hub.reply(req, json!({ "type": "identified", "player_id": player_id }));
        Ok(())
    }

    /// The connection of a session ended; the session waits `resume_s` for a resume.
    pub fn connection_lost(&self, sid: SessionId, conn: u64) {
        let mut hub = self.lock();
        let Some(s) = hub.sessions.get_mut(&sid) else { return };
        if s.conn != conn {
            return;
        }
        s.link = None;
        s.detached_at = Some(Instant::now());
        tracing::debug!(session = sid, "connection lost; waiting for resume");
        self.after_detach(&mut hub, sid);
    }

    /// Runs the timers: resume expiry and the feature timers.
    pub fn tick(&self, now: Instant) {
        let mut hub = self.lock();
        let expired: Vec<SessionId> = hub
            .sessions
            .iter()
            .filter(|(_, s)| s.detached_at.is_some_and(|t| now.duration_since(t) >= self.cfg.timers.resume))
            .map(|(sid, _)| *sid)
            .collect();
        for sid in expired {
            self.release_session(&mut hub, sid);
        }
        self.tick_features(&mut hub, now);
    }

    /// Ends a session for good: frees its seats and forgets its secret.
    pub fn release_session(&self, hub: &mut Hub, sid: SessionId) {
        self.before_release(hub, sid);
        if let Some(s) = hub.sessions.remove(&sid) {
            hub.by_secret.remove(&s.secret);
            if let Some(p) = s.player {
                if hub.by_player.get(&p.player_id) == Some(&sid) {
                    hub.by_player.remove(&p.player_id);
                }
            }
            hub.uncount_prefix(s.prefix);
            if let Some(link) = s.link {
                link.close();
            }
            tracing::debug!(session = sid, "session released");
        }
    }
}

impl Hub {
    pub fn new(ratings: crate::ratings::Ratings) -> Hub {
        Hub {
            ratings,
            next_session: 0,
            next_conn: 0,
            sessions: HashMap::new(),
            by_secret: HashMap::new(),
            by_player: HashMap::new(),
            code_tries_by_prefix: HashMap::new(),
            sessions_by_prefix: HashMap::new(),
            lobbies: HashMap::new(),
            matches: HashMap::new(),
            report_tokens: HashMap::new(),
            queue: Vec::new(),
            ended_matches: HashMap::new(),
            answered: false,
        }
    }

    /// Queues a message for a session. A connection too slow to drain its outbox is closed: the
    /// session then waits for a resume like any lost connection.
    pub fn send(&mut self, sid: SessionId, msg: Value) {
        let Some(s) = self.sessions.get_mut(&sid) else { return };
        let Some(link) = &s.link else { return };
        if link.tx.try_send(msg.to_string()).is_err() {
            tracing::debug!(session = sid, "outbox full; closing connection");
            link.close();
            s.link = None;
            s.detached_at = Some(Instant::now());
        }
    }

    fn uncount_prefix(&mut self, prefix: Prefix) {
        if let Some(n) = self.sessions_by_prefix.get_mut(&prefix) {
            *n -= 1;
            if *n == 0 {
                self.sessions_by_prefix.remove(&prefix);
            }
        }
    }

    /// Sends the answer to a request: it alone carries `re` (§2).
    pub fn reply(&mut self, req: Req, mut msg: Value) {
        if let Some(id) = req.id {
            msg["re"] = json!(id);
            self.answered = true;
        }
        self.send(req.sid, msg);
    }

    /// `ok{re}`: the answer to a request that has no other (§5.3). Nothing without an id.
    pub fn ok(&mut self, req: Req) {
        if req.id.is_some() && !self.answered {
            self.reply(req, json!({ "type": "ok" }));
        }
    }

    pub fn session(&self, sid: SessionId) -> Result<&Session, Fail> {
        self.sessions.get(&sid).ok_or(Fail::new(Code::WrongState, "no session"))
    }
}
