//! End of match (§10): result comparison, `match.end`, ratings; and the relay, TURN, leaderboard and
//! profile messages (§8.2, §8.3, §11).

use crate::canonical::canonical;
use crate::hub::{Hub, Req, Shared};
use crate::ids;
use crate::lobby::Seat;
use crate::matches::present;
use crate::proto::{bad, fail, Code, Fail, Fields};
use hmac::{Hmac, Mac};
use serde_json::{json, Value};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

/// Report tokens stay valid this long after `match.go`.
pub const REPORT_TOKEN_LIFETIME: Duration = Duration::from_secs(6 * 3600);
pub const TURN_TTL_S: u64 = 600;

impl Shared {
    pub(crate) fn match_result(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let match_id = f.uid("match")?.to_string();
        let tick = f.uint("tick", u32::MAX as u64)?;
        let outcome = f.get("outcome").cloned().ok_or_else(|| bad("outcome is required"))?;
        let state_hash = f.str("state_hash", 11)?.to_string();
        if ids::b64_decode_canonical(&state_hash).is_none_or(|b| b.len() != 8) {
            return Err(bad("state_hash is 8 bytes in base64url"));
        }
        let places = f.get("places").cloned().ok_or_else(|| bad("places is required"))?;
        let comparable = json!({ "tick": tick, "outcome": outcome, "places": places, "state_hash": state_hash });
        let bytes = canonical(&comparable).map_err(|_| bad("outcome is not hashable JSON (§2)"))?;
        let m = hub.matches.get_mut(&match_id).ok_or(Fail::new(Code::NotFound, "no such match"))?;
        check_places(&places, &m.seats)?;
        let Some(peer) = m.peers.iter_mut().find(|p| p.device == Some(req.sid)) else {
            return fail(Code::NotAllowed, "not a peer of this match");
        };
        if peer.dropped {
            return fail(Code::WrongState, "this peer was dropped");
        }
        // A repeated result is ignored if equal and refused if different (§7.1).
        match &peer.result {
            Some((b, _)) if *b == bytes => return Ok(()),
            Some(_) => return fail(Code::WrongState, "this peer already sent another result"),
            None => {}
        }
        peer.result = Some((bytes, comparable));
        if m.first_result_at.is_none() {
            m.first_result_at = Some(Instant::now());
        }
        hub.ok(req);
        self.try_finish(hub, &match_id, false);
        Ok(())
    }

    pub(crate) fn match_desync(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let match_id = f.uid("match")?;
        f.uint("tick", u32::MAX as u64)?;
        let m = hub.matches.get_mut(match_id).ok_or(Fail::new(Code::NotFound, "no such match"))?;
        let Some(peer) = m.peers.iter_mut().find(|p| p.device == Some(req.sid)) else {
            return fail(Code::NotAllowed, "not a peer of this match");
        };
        peer.desync = true;
        tracing::debug!("match desync reported");
        Ok(())
    }

    /// Ends the match when every device peer still in play sent its result, or when `force`
    /// (30 s after the first result, or no device peer left).
    pub(crate) fn try_finish(&self, hub: &mut Hub, match_id: &str, force: bool) {
        let Some(m) = hub.matches.get(match_id) else { return };
        if !m.playing {
            return;
        }
        let waiting = m.live_peers().any(|p| p.result.is_none() && !p.gone);
        if waiting && !force {
            return;
        }
        let m = hub.matches.remove(match_id).expect("checked");
        let results: Vec<&(Vec<u8>, Value)> = m.human_peers().filter_map(|p| p.result.as_ref()).collect();
        let agreed = results.first().filter(|first| results.iter().all(|r| r.0 == first.0)).map(|r| &r.1);
        let mut end = json!({ "type": "match.end", "match": match_id, "rated": false });
        match agreed {
            Some(result) => {
                end["outcome"] = result["outcome"].clone();
                end["places"] = result["places"].clone();
                let rated_queue = m.queue.as_deref().and_then(|q| self.features.queue(q)).is_some_and(|q| q.rated);
                // Rated only when every device peer sent the same result, with no desync and no drop (§10).
                let everyone = m.human_peers().all(|p| p.result.is_some());
                if rated_queue && everyone && !m.desync() && !m.had_drop {
                    end["rated"] = json!(self.rate(hub, &m, &result["places"]));
                }
            }
            None => end["disputed"] = json!(true),
        }
        record_conduct(hub, &m, agreed.is_none());
        tracing::debug!(rated = end["rated"].as_bool(), disputed = agreed.is_none(), "match ended");
        self.match_removed(hub, &m);
        if let Some(lobby) = hub.lobbies.get(&m.lobby) {
            for sid in lobby.audience() {
                if present(hub, sid, &m.lobby) {
                    hub.send(sid, end.clone());
                }
            }
        }
        self.reopen_lobby(hub, &m.lobby);
    }

    /// Rates the identified human seats by their agreed places. Bot seats and guests never count.
    /// How places become Glicko-2 games is this server's choice (NOTES.md, "Rating").
    fn rate(&self, hub: &mut Hub, m: &crate::matches::Match, places: &Value) -> bool {
        let place_of = |seat: usize| {
            places.as_array()?.iter().find(|p| p["seat"].as_u64() == Some(seat as u64))?["place"].as_u64()
        };
        let mut players: Vec<(String, String, u64)> = Vec::new();
        for (i, seat) in m.seats.iter().enumerate() {
            if let Seat::Human { player_id: Some(pid), name, .. } = seat {
                if let Some(place) = place_of(i) {
                    if !players.iter().any(|(p, _, _)| p == pid) {
                        players.push((pid.clone(), name.clone(), place));
                    }
                }
            }
        }
        if players.len() < 2 {
            return false;
        }
        let queue = m.queue.clone().unwrap_or_default();
        hub.ratings.rate_match(&queue, &players);
        true
    }

    pub(crate) fn tick_results(&self, hub: &mut Hub, now: Instant) {
        let due: Vec<String> = hub
            .matches
            .values()
            .filter(|m| m.first_result_at.is_some_and(|t| now.saturating_duration_since(t) >= self.cfg.timers.results))
            .map(|m| m.id.clone())
            .collect();
        for id in due {
            self.try_finish(hub, &id, true);
        }
        hub.report_tokens.retain(|_, (_, expires)| *expires > now);
    }

    pub(crate) fn relay_open(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let match_id = f.uid("match")?.to_string();
        let relay = self.relay.as_ref().ok_or(Fail::new(Code::FeatureOff, "relay is off"))?;
        let m = hub.matches.get(&match_id).ok_or(Fail::new(Code::NotFound, "no such match"))?;
        let peer =
            m.peer_of(req.sid).filter(|p| !p.dropped).ok_or(Fail::new(Code::NotAllowed, "not a peer of this match"))?;
        let peer_no = peer.peer;
        session_rate(hub, req, |s| &mut s.relay_window, RELAY_OPEN_PERIOD, "relay.open: 1 per 2 s")?;
        let token =
            relay.table.lock().unwrap_or_else(|p| p.into_inner()).issue(&match_id, Some(peer_no), Instant::now());
        hub.reply(
            req,
            json!({ "type": "relay.ticket", "match": match_id, "udp": relay.public, "token": ids::b64(&token),
                    "expires_s": crate::relay::TICKET_LIFETIME.as_secs() }),
        );
        Ok(())
    }

    pub(crate) fn turn_request(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let match_id = f.uid("match")?;
        let secret = self.cfg.turn_secret.as_ref().ok_or(Fail::new(Code::FeatureOff, "turn is off"))?;
        let m = hub.matches.get(match_id).ok_or(Fail::new(Code::NotFound, "no such match"))?;
        let peer =
            m.peer_of(req.sid).filter(|p| !p.dropped).ok_or(Fail::new(Code::NotAllowed, "not a peer of this match"))?;
        let peer_no = peer.peer;
        session_rate(hub, req, |s| &mut s.turn_window, TURN_REQUEST_PERIOD, "turn.request: 1 per 60 s")?;
        let now = SystemTime::now().duration_since(UNIX_EPOCH).map(|d| d.as_secs()).unwrap_or(0);
        // Unique per request and mapped to (match, peer) here, so a TURN server's logs or hooks can tell
        // whose allocation it is; the match ID itself never leaves the session (§8.3).
        let username = format!("{}:{}", now + TURN_TTL_S, ids::b64(&ids::random_bytes::<16>()));
        if let Some(m) = hub.matches.get_mut(match_id) {
            m.turn_users.push((username.clone(), peer_no));
        }
        let mut mac = Hmac::<sha1::Sha1>::new_from_slice(secret.as_bytes()).expect("HMAC takes any key length");
        mac.update(username.as_bytes());
        let credential = ids::b64_std(&mac.finalize().into_bytes());
        hub.reply(
            req,
            json!({ "type": "turn.credentials", "urls": self.cfg.turn_urls, "username": username,
                    "credential": credential, "ttl_s": TURN_TTL_S }),
        );
        Ok(())
    }

    pub(crate) fn leaderboard_get(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let queue = f.str("queue", 32)?.to_string();
        let offset = f.opt_uint("offset", u32::MAX as u64)?.unwrap_or(0) as usize;
        let count = f.opt_uint("count", 100)?.unwrap_or(100) as usize;
        if count == 0 {
            return Err(bad("count is 1 to 100"));
        }
        let now = Instant::now();
        let s = hub.sessions.get_mut(&req.sid).ok_or_else(|| bad("no session"))?;
        if !s.leaderboard_window.hit(now, crate::lobbies::LIST_PERIOD, 1, 1) {
            let wait = s.leaderboard_window.retry_after_s(now, crate::lobbies::LIST_PERIOD);
            return Err(Fail::rate_limited("leaderboard.get: 1 per 2 s", wait));
        }
        if self.features.queue(&queue).is_none() {
            return fail(Code::NotFound, "this server has no such queue");
        }
        let rows: Vec<Value> = hub
            .ratings
            .ranking(&queue)
            .into_iter()
            .enumerate()
            .skip(offset)
            .take(count)
            .map(|(i, (id, p, r))| {
                json!({ "rank": i + 1, "player_id": id, "name": p.name, "rating": round1(r.rating),
                        "deviation": round1(r.deviation), "matches": r.matches })
            })
            .collect();
        hub.reply(req, json!({ "type": "leaderboard", "queue": queue, "rows": rows }));
        Ok(())
    }

    pub(crate) fn profile_get(&self, hub: &mut Hub, req: Req, f: &Fields) -> Result<(), Fail> {
        let player_id = f.str("player_id", 32)?;
        if !ids::is_hex128(player_id) {
            return Err(bad("player_id is 32 lowercase hex digits"));
        }
        let record = hub.ratings.file.players.get(player_id).ok_or(Fail::new(Code::NotFound, "no such player"))?;
        let ratings: serde_json::Map<String, Value> = record
            .ratings
            .iter()
            .map(|(q, r)| {
                (
                    q.clone(),
                    json!({ "rating": round1(r.rating), "deviation": round1(r.deviation), "matches": r.matches }),
                )
            })
            .collect();
        let profile = json!({ "type": "profile", "player_id": player_id, "name": record.name, "ratings": ratings });
        hub.reply(req, profile);
        Ok(())
    }

    /// The match began play: the server's bots join the relay.
    pub(crate) fn start_bots(&self, hub: &mut Hub, match_id: &str) {
        let (Some(relay), Some(m)) = (self.relay.as_ref(), hub.matches.get(match_id)) else { return };
        let Some(bot) = m.peers.iter().find(|p| p.device.is_none()) else { return };
        let neutral = m.prepare["input"]["neutral"]
            .as_str()
            .and_then(ids::b64_decode)
            .unwrap_or_else(|| vec![0; m.input_bytes()]);
        relay.table.lock().unwrap_or_else(|p| p.into_inner()).add_bot(match_id, bot.peer, bot.seats.len(), neutral);
    }

    pub(crate) fn stop_relay(&self, match_id: &str) {
        if let Some(relay) = &self.relay {
            relay.table.lock().unwrap_or_else(|p| p.into_inner()).remove_match(match_id);
        }
    }

    /// A dropped peer's relay token dies with its place in the match (§8.2, §9.2).
    pub(crate) fn stop_peer_relay(&self, match_id: &str, peer: u8) {
        if let Some(relay) = &self.relay {
            relay.table.lock().unwrap_or_else(|p| p.into_inner()).remove_peer(match_id, peer);
        }
    }

    /// Takes a report token if it is valid (single use): returns its match.
    pub fn take_report_token(&self, token: &str) -> Option<String> {
        let mut hub = self.lock();
        let (match_id, expires) = hub.report_tokens.remove(token)?;
        (expires > Instant::now()).then_some(match_id)
    }
}

/// `relay.open`: 1 per 2 s; `turn.request`: 1 per 60 s (§12).
const RELAY_OPEN_PERIOD: Duration = Duration::from_secs(2);
const TURN_REQUEST_PERIOD: Duration = Duration::from_secs(60);

/// One request per `period` for this session, else `rate_limited` with `retry_after_s`.
fn session_rate(
    hub: &mut Hub,
    req: Req,
    window: impl Fn(&mut crate::hub::Session) -> &mut crate::limits::Window,
    period: Duration,
    message: &'static str,
) -> Result<(), Fail> {
    let now = Instant::now();
    let s = hub.sessions.get_mut(&req.sid).ok_or_else(|| bad("no session"))?;
    let w = window(s);
    if w.hit(now, period, 1, 1) {
        Ok(())
    } else {
        Err(Fail::rate_limited(message, w.retry_after_s(now, period)))
    }
}

/// `places` (§10): one `{seat, place}` per non-empty seat, sorted by seat, `place` from 1.
fn check_places(places: &Value, seats: &[Seat]) -> Result<(), Fail> {
    let list = places.as_array().ok_or_else(|| bad("places is a list"))?;
    let expected: Vec<usize> = (0..seats.len()).filter(|i| !matches!(seats[*i], Seat::Empty)).collect();
    if list.len() != expected.len() {
        return Err(bad("places has one entry per non-empty seat"));
    }
    for (item, seat) in list.iter().zip(expected) {
        let f = Fields(item.as_object().ok_or_else(|| bad("each place is {seat, place}"))?);
        if f.uint("seat", 63)? as usize != seat {
            return Err(bad("places is sorted by seat and names every non-empty seat"));
        }
        if f.uint("place", 64)? == 0 {
            return Err(bad("place starts at 1"));
        }
    }
    Ok(())
}

/// Counts disputes, desyncs and missing results per identified player (§10), whatever the outcome.
/// A dispute counts for every identified player of the match: the server cannot tell who lied.
fn record_conduct(hub: &mut Hub, m: &crate::matches::Match, disputed: bool) {
    for p in m.human_peers() {
        let missing = p.result.is_none() && !p.dropped;
        for seat in &p.seats {
            if let Some(Seat::Human { player_id: Some(pid), name, .. }) = m.seats.get(*seat) {
                hub.ratings.record_conduct(pid, name, disputed, p.desync, missing);
            }
        }
    }
}

fn round1(x: f64) -> f64 {
    (x * 10.0).round() / 10.0
}
