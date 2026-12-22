//! Test harness: a real server on ephemeral ports, spoken to over HTTP and WebSocket only.
#![allow(dead_code)]

use futures_util::{SinkExt, StreamExt};
use serde_json::{json, Value};
use std::net::SocketAddr;
use std::path::PathBuf;
use std::time::Duration;
use tfnet_server::config::Config;
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::net::TcpStream;
use tokio_tungstenite::tungstenite::Message;
use tokio_tungstenite::{MaybeTlsStream, WebSocketStream};

pub const WAIT: Duration = Duration::from_secs(5);

/// A temporary directory removed when the guard drops, private key included.
pub struct TempDir(PathBuf);

impl TempDir {
    pub fn new() -> TempDir {
        let n: u64 = rand_u64();
        let dir = std::env::temp_dir().join(format!("tfnet-test-{n:016x}"));
        std::fs::create_dir_all(&dir).unwrap();
        TempDir(dir)
    }

    pub fn path(&self) -> &std::path::Path {
        &self.0
    }
}

impl Drop for TempDir {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

thread_local! {
    /// Directories made by `temp_dir` on this test's thread, removed when the thread (the test) ends.
    static TEMP_DIRS: std::cell::RefCell<Vec<TempDir>> = const { std::cell::RefCell::new(Vec::new()) };
}

/// A fresh directory that lives until the end of the calling test.
pub fn temp_dir() -> PathBuf {
    let dir = TempDir::new();
    let path = dir.path().to_path_buf();
    TEMP_DIRS.with(|d| d.borrow_mut().push(dir));
    path
}

fn rand_u64() -> u64 {
    use std::hash::{BuildHasher, Hasher};
    let mut h = std::collections::hash_map::RandomState::new().build_hasher();
    h.write_u128(std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).unwrap().as_nanos());
    h.finish()
}

pub fn test_config() -> Config {
    Config {
        listen: "127.0.0.1:0".parse().unwrap(),
        relay_udp: "127.0.0.1:0".parse().unwrap(),
        data_dir: temp_dir(),
        games: tfnet_server::config::parse_games("example-game:1.4").unwrap(),
        ..Config::default()
    }
}

/// The `input` object the tests' lobbies use (§7): 4 bytes per tick, neutral all zero.
pub fn test_input() -> Value {
    json!({ "mode": "rollback", "tick_hz": 60, "input_bytes": 4, "neutral": "AAAAAA", "delay": 2, "max_prediction": 8, "state_every": 60 })
}

/// The `hello.nonce` the tests send.
pub const NONCE: [u8; 32] = [9u8; 32];

pub struct Server {
    pub http: SocketAddr,
    pub relay: Option<SocketAddr>,
    pub server_id: String,
    pub cfg_data: PathBuf,
}

pub async fn start(cfg: Config) -> Server {
    let data = cfg.data_dir.clone();
    let r = tfnet_server::start(cfg).await.expect("server starts");
    Server { http: r.http, relay: r.relay_udp, server_id: r.server_id, cfg_data: data }
}

pub async fn start_default() -> Server {
    start(test_config()).await
}

/// A minimal HTTP/1.1 client: returns (status, lowercase headers, body).
pub async fn http(
    addr: SocketAddr,
    method: &str,
    path: &str,
    headers: &[(&str, &str)],
    body: &[u8],
) -> (u16, Vec<(String, String)>, Vec<u8>) {
    let mut s = TcpStream::connect(addr).await.unwrap();
    let mut req =
        format!("{method} {path} HTTP/1.1\r\nhost: test\r\nconnection: close\r\ncontent-length: {}\r\n", body.len());
    for (k, v) in headers {
        req.push_str(&format!("{k}: {v}\r\n"));
    }
    req.push_str("\r\n");
    s.write_all(req.as_bytes()).await.unwrap();
    s.write_all(body).await.unwrap();
    let mut raw = Vec::new();
    tokio::time::timeout(WAIT, s.read_to_end(&mut raw)).await.expect("http answer in time").unwrap();
    let split = raw.windows(4).position(|w| w == b"\r\n\r\n").expect("http head");
    let head = String::from_utf8_lossy(&raw[..split]).to_string();
    let mut lines = head.split("\r\n");
    let status: u16 = lines.next().unwrap().split(' ').nth(1).unwrap().parse().unwrap();
    let headers: Vec<(String, String)> =
        lines.filter_map(|l| l.split_once(':')).map(|(k, v)| (k.trim().to_lowercase(), v.trim().to_string())).collect();
    let mut body = raw[split + 4..].to_vec();
    if headers.iter().any(|(k, v)| k == "transfer-encoding" && v.contains("chunked")) {
        body = dechunk(&body);
    }
    (status, headers, body)
}

fn dechunk(mut raw: &[u8]) -> Vec<u8> {
    let mut out = Vec::new();
    loop {
        let Some(eol) = raw.windows(2).position(|w| w == b"\r\n") else { break };
        let size = usize::from_str_radix(std::str::from_utf8(&raw[..eol]).unwrap().trim(), 16).unwrap();
        if size == 0 {
            break;
        }
        out.extend_from_slice(&raw[eol + 2..eol + 2 + size]);
        raw = &raw[eol + 2 + size + 2..];
    }
    out
}

pub async fn capabilities(server: &Server) -> Value {
    let (status, _, body) = http(server.http, "GET", "/.well-known/tfnet", &[], b"").await;
    assert_eq!(status, 200);
    serde_json::from_slice(&body).unwrap()
}

pub struct Client {
    pub ws: WebSocketStream<MaybeTlsStream<TcpStream>>,
    pub welcome: Value,
}

pub async fn connect_raw(server: &Server) -> WebSocketStream<MaybeTlsStream<TcpStream>> {
    let url = format!("ws://{}/tfnet/1", server.http);
    let (ws, _) = tokio_tungstenite::connect_async(url).await.expect("ws connects");
    ws
}

pub fn hello(build: &str) -> Value {
    json!({ "type": "hello", "id": 1, "tfnet": [1], "game": { "id": "example-game", "version": "1.4", "build": build },
            "nonce": b64(&NONCE), "resume": null })
}

impl Client {
    pub async fn connect(server: &Server) -> Client {
        Client::connect_with(server, hello("b1")).await
    }

    pub async fn connect_with(server: &Server, hello: Value) -> Client {
        let mut ws = connect_raw(server).await;
        ws.send(Message::Text(hello.to_string().into())).await.unwrap();
        let mut c = Client { ws, welcome: Value::Null };
        let w = c.recv().await;
        assert_eq!(w["type"], "welcome", "hello answered with {w}");
        c.welcome = w;
        c
    }

    pub async fn send(&mut self, v: Value) {
        self.ws.send(Message::Text(v.to_string().into())).await.unwrap();
    }

    pub async fn send_text(&mut self, t: String) {
        self.ws.send(Message::Text(t.into())).await.unwrap();
    }

    /// Next JSON message; panics after `WAIT`.
    pub async fn recv(&mut self) -> Value {
        self.try_recv(WAIT).await.expect("a message in time")
    }

    /// Next JSON message within `wait`, or None on timeout or close.
    pub async fn try_recv(&mut self, wait: Duration) -> Option<Value> {
        let deadline = tokio::time::Instant::now() + wait;
        loop {
            let msg = tokio::time::timeout_at(deadline, self.ws.next()).await.ok()??;
            match msg.ok()? {
                Message::Text(t) => return Some(serde_json::from_str(t.as_str()).unwrap()),
                Message::Close(_) => return None,
                _ => continue,
            }
        }
    }

    /// Skips messages until one of `kind` arrives.
    pub async fn recv_type(&mut self, kind: &str) -> Value {
        let deadline = tokio::time::Instant::now() + WAIT;
        loop {
            let left = deadline.saturating_duration_since(tokio::time::Instant::now());
            let v = self.try_recv(left).await.unwrap_or_else(|| panic!("no {kind} in time"));
            if v["type"] == kind {
                return v;
            }
        }
    }

    /// Sends a request and waits for the answer carrying `re` = `id`.
    pub async fn request(&mut self, mut v: Value, id: u32) -> Value {
        v["id"] = json!(id);
        self.send(v).await;
        let deadline = tokio::time::Instant::now() + WAIT;
        loop {
            let left = deadline.saturating_duration_since(tokio::time::Instant::now());
            let m = self.try_recv(left).await.unwrap_or_else(|| panic!("no answer to request {id}"));
            if m["re"] == json!(id) {
                return m;
            }
        }
    }

    /// True when the server closes the connection within `wait`.
    pub async fn closed_within(&mut self, wait: Duration) -> bool {
        let deadline = tokio::time::Instant::now() + wait;
        loop {
            match tokio::time::timeout_at(deadline, self.ws.next()).await {
                Err(_) => return false,
                Ok(None) | Ok(Some(Err(_))) | Ok(Some(Ok(Message::Close(_)))) => return true,
                Ok(Some(Ok(_))) => continue,
            }
        }
    }
}

/// The error code of `v`, or `"not an error: <type>"` so a failing comparison shows what came instead.
pub fn code(v: &Value) -> String {
    if v["type"] == "error" {
        v["code"].as_str().unwrap().to_string()
    } else {
        format!("not an error: {}", v["type"])
    }
}

/// A player key held by a test client.
pub struct PlayerKey {
    pub signing: p256::ecdsa::SigningKey,
}

impl PlayerKey {
    pub fn random() -> PlayerKey {
        PlayerKey { signing: p256::ecdsa::SigningKey::random(&mut rand::rngs::OsRng) }
    }

    pub fn public(&self) -> Vec<u8> {
        self.signing.verifying_key().to_encoded_point(false).as_bytes().to_vec()
    }

    pub fn player_id(&self) -> String {
        use sha2::{Digest, Sha256};
        tfnet_server::ids::hex(&Sha256::digest(self.public())[..16])
    }

    pub fn sign_identify(&self, server_id_hex: &str, challenge: &[u8]) -> Vec<u8> {
        use p256::ecdsa::signature::Signer;
        let server_id: Vec<u8> =
            (0..32).step_by(2).map(|i| u8::from_str_radix(&server_id_hex[i..i + 2], 16).unwrap()).collect();
        let mut msg = b"tfnet1/identify".to_vec();
        msg.extend_from_slice(&server_id);
        msg.extend_from_slice(challenge);
        let sig: p256::ecdsa::Signature = self.signing.sign(&msg);
        sig.to_bytes().to_vec()
    }
}

pub fn b64(bytes: &[u8]) -> String {
    use base64::Engine;
    base64::engine::general_purpose::URL_SAFE_NO_PAD.encode(bytes)
}

pub fn unb64(text: &str) -> Vec<u8> {
    use base64::Engine;
    base64::engine::general_purpose::URL_SAFE_NO_PAD.decode(text).unwrap()
}

impl Client {
    /// Identifies with `key` under `name`; returns the `identified` answer.
    pub async fn identify(&mut self, server: &Server, key: &PlayerKey, name: &str) -> Value {
        let challenge = unb64(self.welcome["challenge"].as_str().unwrap());
        let sig = key.sign_identify(&server.server_id, &challenge);
        self.request(json!({"type": "identify", "key": b64(&key.public()), "name": name, "signature": b64(&sig)}), 2)
            .await
    }

    /// Connects and identifies with a new random key.
    pub async fn identified(server: &Server, name: &str) -> (Client, PlayerKey) {
        let mut c = Client::connect(server).await;
        let key = PlayerKey::random();
        let r = c.identify(server, &key, name).await;
        assert_eq!(r["type"], "identified", "{r}");
        (c, key)
    }

    /// Creates a lobby; returns its first `lobby.state`.
    pub async fn create_lobby(&mut self, visibility: &str, seats: u32, players: Value) -> Value {
        let r = self
            .request(json!({"type": "lobby.create", "visibility": visibility, "rules": {"mode": "versus", "map": 3, "rounds": 5},
                            "input": test_input(), "seats": seats, "players": players}), 30)
            .await;
        assert_eq!(r["type"], "lobby.state", "{r}");
        r
    }

    /// Sends a request answered by `ok` (§5.3) and returns the `lobby.state` that follows it.
    pub async fn act(&mut self, msg: Value, id: u32) -> Value {
        let r = self.request(msg.clone(), id).await;
        assert_eq!(r["type"], "ok", "{msg} answered {r}");
        self.recv_type("lobby.state").await
    }
}

pub fn vectors() -> Value {
    let path = std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("../protocols/vectors/vectors.json");
    serde_json::from_str(&std::fs::read_to_string(path).unwrap()).unwrap()
}

/// The §7 agreement computed by the test itself, as a device whose game build is `build`:
/// serde_json's compact output with sorted keys equals RFC 8785 for the integer-only values used here.
pub fn agreement_for(prepare: &Value, build: &str) -> String {
    use sha2::{Digest, Sha256};
    let mut game = prepare["game"].clone();
    game["build"] = json!(build);
    let doc = json!({
        "game": game, "input": prepare["input"], "match": prepare["match"], "peers": prepare["peers"],
        "rules_hash": prepare["rules_hash"], "seats": prepare["seats"], "seed": prepare["seed"], "tfnet": 1,
    });
    let text = serde_json::to_string(&doc).unwrap();
    let mut h = Sha256::new();
    h.update(b"tfnet1/match\n");
    h.update(text.as_bytes());
    b64(&h.finalize())
}

/// Host and one guest in a public lobby, both seats ready; returns (host, guest, last state).
pub async fn two_ready(server: &Server) -> (Client, Client, Value) {
    let mut host = Client::connect(server).await;
    let s = host.create_lobby("public", 2, json!([{"local": 0}])).await;
    let mut guest = Client::connect(server).await;
    guest.request(json!({"type": "lobby.join", "lobby": s["lobby"], "players": [{"local": 0}]}), 31).await;
    host.act(json!({"type": "seat.update", "seat": 0, "ready": true}), 32).await;
    let s = guest.act(json!({"type": "seat.update", "seat": 1, "ready": true}), 33).await;
    loop {
        let h = host.recv_type("lobby.state").await;
        if h["revision"] == s["revision"] {
            break;
        }
    }
    (host, guest, s)
}

/// Starts the match from `host` and returns each side's `match.prepare`.
pub async fn start_match(host: &mut Client, guest: &mut Client, revision: &Value) -> (Value, Value) {
    let ok = host.request(json!({"type": "match.start", "revision": revision}), 34).await;
    assert_eq!(ok["type"], "ok", "{ok}");
    let p = host.recv_type("match.prepare").await;
    let q = guest.recv_type("match.prepare").await;
    (p, q)
}

/// Both devices agree and the match starts; returns (host prepare, guest prepare, host go, guest go).
pub async fn play(host: &mut Client, guest: &mut Client, revision: &Value) -> (Value, Value, Value, Value) {
    let (p, q) = start_match(host, guest, revision).await;
    host.send(json!({"type": "match.ready", "match": p["match"], "agreement": agreement_for(&p, "b1")})).await;
    guest.send(json!({"type": "match.ready", "match": q["match"], "agreement": agreement_for(&q, "b1")})).await;
    let g1 = host.recv_type("match.go").await;
    let g2 = guest.recv_type("match.go").await;
    (p, q, g1, g2)
}

pub fn result(match_id: &Value, places: Value, outcome: Value) -> Value {
    json!({"type": "match.result", "match": match_id, "tick": 9123, "outcome": outcome, "places": places, "state_hash": "AAECAwQFBgc"})
}

/// Starts a match from a lobby the host alone fills (with bots): `match.start`, then its `match.prepare`.
pub async fn start_alone(host: &mut Client, revision: &Value) -> Value {
    let ok = host.request(json!({"type": "match.start", "revision": revision}), 4).await;
    assert_eq!(ok["type"], "ok", "{ok}");
    host.recv_type("match.prepare").await
}

/// A relay datagram: magic, version 1, type, token, then `rest`.
pub fn relay_dgram(kind: u8, token: &[u8], rest: &[u8]) -> Vec<u8> {
    let mut d = vec![0x54, 0x4E, 1, kind];
    d.extend_from_slice(token);
    d.extend_from_slice(rest);
    d
}

pub async fn udp() -> tokio::net::UdpSocket {
    tokio::net::UdpSocket::bind("127.0.0.1:0").await.unwrap()
}

pub async fn udp_recv(s: &tokio::net::UdpSocket, wait: Duration) -> Option<Vec<u8>> {
    let mut buf = vec![0u8; 2048];
    let (n, _) = tokio::time::timeout(wait, s.recv_from(&mut buf)).await.ok()?.ok()?;
    Some(buf[..n].to_vec())
}
