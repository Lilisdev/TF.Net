//! Stage 1: capabilities, feature switches, hello/welcome, errors, request IDs, heartbeat, limits.

mod common;
use common::*;
use futures_util::SinkExt;
use serde_json::json;
use std::time::Duration;
use tokio_tungstenite::tungstenite::Message;

#[tokio::test]
async fn capabilities_are_public_json_with_cors_and_the_key_derived_server_id() {
    let server = start_default().await;
    let (status, headers, body) = http(server.http, "GET", "/.well-known/tfnet", &[("origin", "https://elsewhere.example")], b"").await;
    assert_eq!(status, 200);
    let header = |name: &str| headers.iter().find(|(k, _)| k == name).map(|(_, v)| v.clone());
    assert_eq!(header("access-control-allow-origin").as_deref(), Some("*"));
    assert!(header("content-type").unwrap().starts_with("application/json"));
    assert!(header("set-cookie").is_none());
    let caps: serde_json::Value = serde_json::from_slice(&body).unwrap();
    assert_eq!(caps["tfnet"], 1);
    assert_eq!(caps["server_id"], server.server_id);
    let id = caps["server_id"].as_str().unwrap();
    assert!(id.len() == 32 && id.bytes().all(|c| c.is_ascii_hexdigit() && !c.is_ascii_uppercase()));
    assert!(caps["ws"].as_str().unwrap().starts_with("wss://"));
    let f = &caps["features"];
    assert_eq!(f["lobbies"], true);
    assert_eq!(f["queues"], json!(["casual", "ranked"]));
    assert_eq!(f["server_bots"], json!(["idle@1"]));
    assert!(f["spectators"].as_u64().unwrap() > 0);
    assert!(caps["limits"]["frame_bytes"].as_u64().unwrap() >= 16384);
    assert!(caps["limits"]["messages_per_second"].as_u64().unwrap() >= 10);
}

#[tokio::test]
async fn server_id_is_sha256_prefix_of_the_65_byte_key_in_the_key_file() {
    use sha2::{Digest, Sha256};
    let cfg = test_config();
    let key_path = cfg.data_dir.join("server.key");
    let server = start(cfg).await;
    let secret_hex = std::fs::read_to_string(&key_path).unwrap();
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        assert_eq!(std::fs::metadata(&key_path).unwrap().permissions().mode() & 0o777, 0o600);
    }
    let secret: Vec<u8> = (0..64).step_by(2).map(|i| u8::from_str_radix(&secret_hex.trim()[i..i + 2], 16).unwrap()).collect();
    let signing = p256::ecdsa::SigningKey::from_slice(&secret).unwrap();
    let point = signing.verifying_key().to_encoded_point(false);
    assert_eq!(point.as_bytes().len(), 65);
    let digest = Sha256::digest(point.as_bytes());
    let expected: String = digest[..16].iter().map(|b| format!("{b:02x}")).collect();
    assert_eq!(capabilities(&server).await["server_id"], expected);
    // A restart reuses the same key.
    let mut cfg2 = test_config();
    cfg2.data_dir = server.cfg_data.clone();
    let again = start(cfg2).await;
    assert_eq!(again.server_id, server.server_id);
}

#[tokio::test]
async fn features_turned_off_read_false_empty_or_zero_and_their_messages_answer_feature_off() {
    let mut cfg = test_config();
    cfg.off = tfnet_server::config::parse_off_list("-lobbies,-queues,-relay,-turn,-spectators,-server_bots,-reports,-leaderboard").unwrap();
    let server = start(cfg).await;
    let f = capabilities(&server).await["features"].clone();
    assert_eq!(f["lobbies"], false);
    assert_eq!(f["queues"], json!([]));
    assert_eq!(f["relay"], false);
    assert_eq!(f["turn"], false);
    assert_eq!(f["spectators"], 0);
    assert_eq!(f["server_bots"], json!([]));
    assert_eq!(f["reports"], false);
    assert_eq!(f["leaderboard"], false);

    let mut c = Client::connect(&server).await;
    assert_eq!(c.welcome["features"], json!([]));
    for (i, msg) in [
        json!({"type": "lobby.list"}),
        json!({"type": "lobby.create", "visibility": "public", "rules": {}, "seats": 2, "players": [{"local": 0}]}),
        json!({"type": "queue.join", "queue": "casual", "rules_hash": "AA", "players": [{"local": 0}]}),
        json!({"type": "relay.open", "match": "BwcHBwcHBwcHBwcHBwcHBw"}),
        json!({"type": "turn.request", "match": "BwcHBwcHBwcHBwcHBwcHBw"}),
        json!({"type": "lobby.spectate", "lobby": "BwcHBwcHBwcHBwcHBwcHBw"}),
        json!({"type": "leaderboard.get", "queue": "ranked"}),
        json!({"type": "profile.get", "player_id": "f2282c439f0c5b118568eb86127461c0"}),
    ]
    .into_iter()
    .enumerate()
    {
        let r = c.request(msg.clone(), 100 + i as u32).await;
        assert_eq!(code(&r), "feature_off", "for {msg}");
    }
    let (status, _, _) = http(server.http, "POST", "/tfnet/1/report", &[("authorization", "Bearer AAAA")], b"x").await;
    assert_eq!(status, 404, "the report endpoint is not routed when reports are off");
}

#[tokio::test]
async fn ranked_off_keeps_casual_queue() {
    let mut cfg = test_config();
    cfg.off = vec!["ranked".into()];
    let server = start(cfg).await;
    assert_eq!(capabilities(&server).await["features"]["queues"], json!(["casual"]));
}

#[test]
fn feature_list_rejects_bare_and_unknown_names() {
    use tfnet_server::config::Config;
    let env_with = |v: &'static str| move |k: &str| (k == "TFNET_FEATURES").then(|| v.to_string());
    assert!(Config::from_args_and_env(&[], &env_with("-relay,-turn")).is_ok());
    let bare = Config::from_args_and_env(&[], &env_with("relay")).unwrap_err();
    assert!(bare.contains("-relay"), "{bare}");
    let unknown = Config::from_args_and_env(&[], &env_with("-warp")).unwrap_err();
    assert!(unknown.contains("unknown feature"), "{unknown}");
}

#[test]
fn binary_refuses_bad_feature_list_at_startup() {
    let out = std::process::Command::new(env!("CARGO_BIN_EXE_tfnet-server"))
        .env("TFNET_FEATURES", "relay")
        .env("TFNET_DATA_DIR", temp_dir())
        .env("TFNET_LISTEN", "127.0.0.1:0")
        .output()
        .unwrap();
    assert!(!out.status.success());
    assert!(String::from_utf8_lossy(&out.stderr).contains("TFNET_FEATURES"));
}

#[tokio::test]
async fn hello_gets_welcome_with_secret_session_challenge_and_feature_intersection() {
    let server = start_default().await;
    let mut h = hello("b1");
    h["features"] = json!(["relay", "spectators", "teleport"]);
    let c = Client::connect_with(&server, h).await;
    let w = &c.welcome;
    assert_eq!(w["re"], 1);
    assert_eq!(w["tfnet"], 1);
    assert!(w["session"].as_str().unwrap().len() >= 22);
    let challenge = w["challenge"].as_str().unwrap();
    assert_eq!(challenge.len(), 43, "32 bytes as unpadded base64url");
    assert!(w["heartbeat_s"].as_u64().unwrap() >= 1);
    assert!(w["resume_s"].as_u64().is_some());
    assert_eq!(w["features"], json!(["relay", "spectators"]));
    let other = Client::connect(&server).await;
    assert_ne!(other.welcome["session"], w["session"]);
    assert_ne!(other.welcome["challenge"], w["challenge"]);
}

#[tokio::test]
async fn hello_errors_are_version_unsupported_game_unsupported_and_busy_then_close() {
    let mut cfg = test_config();
    cfg.games = tfnet_server::config::parse_games("example-game:1.4").unwrap();
    cfg.limits.max_sessions = 1;
    let server = start(cfg).await;

    let mut ws = connect_raw(&server).await;
    let mut h = hello("b1");
    h["tfnet"] = json!([2, 3]);
    ws.send(Message::Text(h.to_string().into())).await.unwrap();
    let mut c = Client { ws, welcome: json!(null) };
    let e = c.recv().await;
    assert_eq!(code(&e), "version_unsupported");
    assert_eq!(e["re"], 1);
    assert!(c.closed_within(WAIT).await);

    let mut ws = connect_raw(&server).await;
    let mut h = hello("b1");
    h["game"]["version"] = json!("9.9");
    ws.send(Message::Text(h.to_string().into())).await.unwrap();
    let mut c = Client { ws, welcome: json!(null) };
    assert_eq!(code(&c.recv().await), "game_unsupported");
    assert!(c.closed_within(WAIT).await);

    let _first = Client::connect(&server).await;
    let mut ws = connect_raw(&server).await;
    ws.send(Message::Text(hello("b1").to_string().into())).await.unwrap();
    let mut c = Client { ws, welcome: json!(null) };
    assert_eq!(code(&c.recv().await), "busy");
    assert!(c.closed_within(WAIT).await);
}

#[tokio::test]
async fn first_message_other_than_hello_is_refused_and_closed() {
    let server = start_default().await;
    let mut ws = connect_raw(&server).await;
    ws.send(Message::Text(json!({"type": "lobby.list", "id": 4}).to_string().into())).await.unwrap();
    let mut c = Client { ws, welcome: json!(null) };
    let e = c.recv().await;
    assert_eq!(code(&e), "bad_message");
    assert_eq!(e["re"], 4);
    assert!(c.closed_within(WAIT).await);
}

#[tokio::test]
async fn unknown_types_and_malformed_messages_get_their_codes_and_the_session_stays_open() {
    let server = start_default().await;
    let mut c = Client::connect(&server).await;
    let r = c.request(json!({"type": "teleport", "extra": 1}), 7).await;
    assert_eq!(code(&r), "unknown_type");
    assert_eq!(r["re"], 7);
    c.send_text("not json".into()).await;
    assert_eq!(code(&c.recv().await), "bad_message");
    c.send(json!({"no": "type"})).await;
    assert_eq!(code(&c.recv().await), "bad_message");
    c.send(json!({"type": "teleport", "id": "eight"})).await;
    assert_eq!(code(&c.recv().await), "bad_message", "id must be a uint32");
    let r = c.request(json!({"type": "hello", "tfnet": [1], "game": {"id": "g", "version": "1", "build": "b"}}), 9).await;
    assert_eq!(code(&r), "wrong_state");
    // Requests without an id get answers without re.
    c.send(json!({"type": "teleport"})).await;
    let e = c.recv().await;
    assert_eq!(code(&e), "unknown_type");
    assert!(e.get("re").is_none());
}

#[tokio::test]
async fn oversized_frames_get_too_large_and_are_dropped() {
    let mut cfg = test_config();
    cfg.limits.frame_bytes = 16384;
    let server = start(cfg).await;
    let mut c = Client::connect(&server).await;
    let big = json!({"type": "lobby.list", "id": 3, "pad": "x".repeat(20000)}).to_string();
    c.send_text(big).await;
    let e = c.recv().await;
    assert_eq!(code(&e), "too_large");
    let r = c.request(json!({"type": "teleport"}), 4).await;
    assert_eq!(code(&r), "unknown_type", "the session survives a dropped frame");
}

#[tokio::test]
async fn message_rate_is_limited_then_the_session_closes_when_it_stays_over() {
    let mut cfg = test_config();
    cfg.limits.messages_per_second = 10;
    cfg.timers.rate_close = Duration::from_millis(1500);
    let server = start(cfg).await;
    let mut c = Client::connect(&server).await;
    for _ in 0..12 {
        c.send(json!({"type": "teleport"})).await;
    }
    let mut codes = Vec::new();
    while let Some(m) = c.try_recv(Duration::from_millis(300)).await {
        codes.push(m["code"].as_str().unwrap().to_string());
    }
    assert_eq!(codes.iter().filter(|c| *c == "unknown_type").count(), 9, "{codes:?}");
    assert_eq!(codes.iter().filter(|c| *c == "rate_limited").count(), 1, "{codes:?}");
    // Keep flooding: the server closes the session.
    let mut closed = false;
    for _ in 0..40 {
        for _ in 0..15 {
            if c.ws.send(Message::Text(json!({"type": "teleport"}).to_string().into())).await.is_err() {
                closed = true;
                break;
            }
        }
        if closed || c.closed_within(Duration::from_millis(100)).await {
            closed = true;
            break;
        }
    }
    assert!(closed, "a session over the rate for rate_close is closed");
}

#[tokio::test]
async fn server_pings_and_closes_a_silent_client_after_three_heartbeats() {
    use tokio::io::{AsyncReadExt, AsyncWriteExt};
    let mut cfg = test_config();
    cfg.timers.heartbeat = Duration::from_secs(1);
    let server = start(cfg).await;
    // A raw WebSocket client that never answers pings, so the server hears nothing.
    let mut tcp = tokio::net::TcpStream::connect(server.http).await.unwrap();
    let upgrade = "GET /tfnet/1 HTTP/1.1\r\nhost: test\r\nupgrade: websocket\r\nconnection: Upgrade\r\n\
                   sec-websocket-key: dGhlIHNhbXBsZSBub25jZQ==\r\nsec-websocket-version: 13\r\n\r\n";
    tcp.write_all(upgrade.as_bytes()).await.unwrap();
    let hello = hello("b1").to_string().into_bytes();
    let mut frame = if hello.len() < 126 {
        vec![0x81u8, 0x80 | hello.len() as u8, 0, 0, 0, 0]
    } else {
        vec![0x81u8, 0x80 | 126, (hello.len() >> 8) as u8, hello.len() as u8, 0, 0, 0, 0]
    };
    frame.extend_from_slice(&hello);
    tcp.write_all(&frame).await.unwrap();
    let mut raw = Vec::new();
    let started = tokio::time::Instant::now();
    let closed = tokio::time::timeout(Duration::from_secs(8), async {
        let mut buf = [0u8; 4096];
        loop {
            match tcp.read(&mut buf).await {
                Ok(0) | Err(_) => return,
                Ok(n) => raw.extend_from_slice(&buf[..n]),
            }
        }
    })
    .await
    .is_ok();
    let head_end = raw.windows(4).position(|w| w == b"\r\n\r\n").unwrap() + 4;
    let mut frames = Vec::new();
    let mut at = head_end;
    while at + 2 <= raw.len() {
        let opcode = raw[at] & 0x0f;
        let (len, header) = match raw[at + 1] & 0x7f {
            126 => (((raw[at + 2] as usize) << 8) | raw[at + 3] as usize, 4),
            n => (n as usize, 2),
        };
        frames.push(opcode);
        at += header + len;
    }
    assert_eq!(frames.first(), Some(&0x1), "welcome text frame first: {frames:?}");
    assert!(frames.contains(&0x9), "the server sends pings every heartbeat_s: {frames:?}");
    assert!(closed, "a client silent for 3 x heartbeat_s is closed");
    let waited = started.elapsed();
    assert!(waited >= Duration::from_millis(2500), "closed too early: {waited:?}");
}

#[tokio::test]
async fn a_client_that_keeps_talking_stays_connected() {
    let mut cfg = test_config();
    cfg.timers.heartbeat = Duration::from_secs(1);
    let server = start(cfg).await;
    let mut c = Client::connect(&server).await;
    for i in 0..5 {
        tokio::time::sleep(Duration::from_millis(900)).await;
        let r = c.request(json!({"type": "teleport"}), i).await;
        assert_eq!(code(&r), "unknown_type");
    }
}
