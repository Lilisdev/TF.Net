//! Stage 2: identity, resume and replacement, lobbies (§4.2, §4.3, §5).

mod common;
use common::*;
use serde_json::{json, Value};
use std::time::Duration;

#[tokio::test]
async fn identify_returns_the_key_derived_player_id_and_refuses_bad_signatures() {
    let server = start_default().await;
    let mut c = Client::connect(&server).await;
    let key = PlayerKey::random();
    let r = c.identify(&server, &key, "LILI").await;
    assert_eq!(r["type"], "identified");
    assert_eq!(r["re"], 2);
    assert_eq!(r["player_id"], key.player_id());

    // Signed over another session's challenge: refused.
    let mut other = Client::connect(&server).await;
    let stolen = key.sign_identify(&server.server_id, &unb64(c.welcome["challenge"].as_str().unwrap()));
    let r = other
        .request(json!({"type": "identify", "key": b64(&key.public()), "name": "LILI", "signature": b64(&stolen)}), 3)
        .await;
    assert_eq!(code(&r), "bad_signature");
    // Signed for another server_id: refused.
    let wrong = key.sign_identify("00000000000000000000000000000000", &unb64(other.welcome["challenge"].as_str().unwrap()));
    let r = other
        .request(json!({"type": "identify", "key": b64(&key.public()), "name": "LILI", "signature": b64(&wrong)}), 4)
        .await;
    assert_eq!(code(&r), "bad_signature");
    // The vector's key with its signature belongs to another server and challenge.
    let v = vectors()["identify"].clone();
    let r = other.request(json!({"type": "identify", "key": v["key"], "name": "LILI", "signature": v["signature"]}), 5).await;
    assert_eq!(code(&r), "bad_signature");
    let r = other.request(json!({"type": "identify", "key": "AAAA", "name": "", "signature": "AAAA"}), 6).await;
    assert_eq!(code(&r), "bad_message");
}

#[tokio::test]
async fn a_new_session_for_the_same_player_replaces_the_older_one() {
    let server = start_default().await;
    let (mut first, key) = Client::identified(&server, "LILI").await;
    first.create_lobby("public", 2, json!([{"local": 0, "player_id": key.player_id()}])).await;
    let mut second = Client::connect(&server).await;
    let r = second.identify(&server, &key, "LILI").await;
    assert_eq!(r["player_id"], key.player_id());
    let e = first.try_recv(WAIT).await;
    assert_eq!(e.as_ref().map(code).as_deref(), Some("replaced"), "the older session hears why it closes");
    assert!(first.closed_within(WAIT).await);
    // The replaced session's seats are gone: its lobby closed.
    let mut probe = Client::connect(&server).await;
    let list = probe.request(json!({"type": "lobby.list"}), 9).await;
    assert_eq!(list["lobbies"], json!([]));
}

#[tokio::test]
async fn resume_within_resume_s_gives_back_seats_and_lobby_then_they_are_released() {
    let mut cfg = test_config();
    cfg.timers.resume = Duration::from_secs(2);
    let server = start(cfg).await;
    let (mut a, _) = Client::identified(&server, "LILI").await;
    let state = a.create_lobby("public", 3, json!([{"local": 0}])).await;
    let lobby = state["lobby"].clone();
    let mut b = Client::connect(&server).await;
    let joined = b.request(json!({"type": "lobby.join", "lobby": lobby, "players": [{"local": 0}]}), 5).await;
    assert_eq!(joined["seats"][1]["kind"], "human");
    let session = b.welcome["session"].clone();
    drop(b);
    tokio::time::sleep(Duration::from_millis(300)).await;

    let mut h = hello("b1");
    h["resume"] = session.clone();
    let mut b2 = Client::connect_with(&server, h).await;
    assert_ne!(b2.welcome["session"], session, "a resumed session gets a fresh secret");
    let back = b2.recv_type("lobby.state").await;
    assert_eq!(back["lobby"], lobby);
    assert_eq!(back["seats"][1]["kind"], "human", "the seat came back");
    let r = b2.request(json!({"type": "seat.update", "seat": 1, "ready": true}), 6).await;
    assert_eq!(r["seats"][1]["ready"], true, "the resumed session still owns its seat");

    // The old secret no longer resumes anything.
    let mut h = hello("b1");
    h["resume"] = session;
    let mut stale = Client::connect_with(&server, h).await;
    assert!(stale.try_recv(Duration::from_millis(300)).await.is_none(), "an old secret resumes nothing");
    let r = stale.request(json!({"type": "seat.update", "seat": 1, "ready": false}), 7).await;
    assert_eq!(code(&r), "wrong_state");

    // Lost again: after resume_s the seat is released.
    let secret = b2.welcome["session"].clone();
    drop(b2);
    let freed = loop {
        let s = a.recv_type("lobby.state").await;
        if s["seats"][1]["kind"] == "empty" {
            break s;
        }
    };
    assert_eq!(freed["seats"][1], json!({"seat": 1, "kind": "empty"}));
    let mut h = hello("b1");
    h["resume"] = secret;
    let mut late = Client::connect_with(&server, h).await;
    assert!(late.try_recv(Duration::from_millis(400)).await.is_none(), "nothing to resume after resume_s");
}

#[tokio::test]
async fn several_local_players_and_guests_share_one_device() {
    let server = start_default().await;
    let (mut a, key) = Client::identified(&server, "LILI").await;
    let s = a
        .create_lobby("public", 4, json!([{"local": 0, "player_id": key.player_id()}, {"local": 1}, {"local": 2, "name": "KIM"}]))
        .await;
    let seats = s["seats"].as_array().unwrap();
    assert_eq!(seats[0]["player_id"], key.player_id());
    assert_eq!(seats[0]["name"], "LILI");
    assert_eq!(seats[0]["device"], "d1");
    assert_eq!(seats[1]["device"], "d1");
    assert_eq!(seats[1]["local"], 1);
    assert!(seats[1].get("player_id").is_none(), "a guest has no player_id");
    assert_eq!(seats[1]["name"], "LILI+1");
    assert_eq!(seats[2]["name"], "KIM");
    assert_eq!(seats[3]["kind"], "empty");
    assert_eq!(s["host"], "d1");
    assert_eq!(s["revision"], 1);

    // A player_id that is not the session's proven identity is refused.
    let mut b = Client::connect(&server).await;
    let r = b
        .request(json!({"type": "lobby.join", "lobby": s["lobby"], "players": [{"local": 0, "player_id": key.player_id()}]}), 3)
        .await;
    assert_eq!(code(&r), "not_allowed");
    let r = b.request(json!({"type": "lobby.join", "lobby": s["lobby"], "players": [{"local": 0}, {"local": 0}]}), 4).await;
    assert_eq!(code(&r), "bad_message");
    let r = b.request(json!({"type": "lobby.join", "lobby": s["lobby"], "players": [{"local": 0}, {"local": 1}]}), 5).await;
    assert_eq!(code(&r), "lobby_full");
    let r = b.request(json!({"type": "lobby.join", "lobby": s["lobby"], "players": [{"local": 3}]}), 6).await;
    assert_eq!(r["seats"][3]["device"], "d2");
    assert_eq!(r["revision"], 2);
    let st = a.recv_type("lobby.state").await;
    assert_eq!(st["revision"], 2, "every member gets the full state");
}

#[tokio::test]
async fn ownership_table_is_enforced_with_not_allowed() {
    let server = start_default().await;
    let mut host = Client::connect(&server).await;
    let s = host.create_lobby("public", 3, json!([{"local": 0}])).await;
    let mut guest = Client::connect(&server).await;
    let s = guest.request(json!({"type": "lobby.join", "lobby": s["lobby"], "players": [{"local": 0}]}), 3).await;
    let rev = s["revision"].clone();
    let _ = host.recv_type("lobby.state").await;

    // Host-only members.
    for (i, msg) in [
        json!({"type": "lobby.update", "revision": rev, "rules": {"map": 9}}),
        json!({"type": "lobby.update", "revision": rev, "visibility": "private"}),
        json!({"type": "lobby.update", "revision": rev, "seats": 2}),
        json!({"type": "seat.bot", "seat": 2, "bot": "idle@1", "where": "server"}),
        json!({"type": "seat.kick", "seat": 0}),
    ]
    .into_iter()
    .enumerate()
    {
        let r = guest.request(msg.clone(), 10 + i as u32).await;
        assert_eq!(code(&r), "not_allowed", "guest sent {msg}");
    }
    // Seat members belong to the seat's device, even for the host.
    let r = host.request(json!({"type": "seat.update", "seat": 1, "ready": true}), 20).await;
    assert_eq!(code(&r), "not_allowed");
    let r = guest.request(json!({"type": "seat.update", "seat": 0, "choice": {"c": 1}}), 21).await;
    assert_eq!(code(&r), "not_allowed");
    // Server-owned members cannot be set through any message: they are ignored as unknown members.
    let r = guest
        .request(json!({"type": "seat.update", "seat": 1, "ready": true, "device": "d1", "player_id": "00000000000000000000000000000000"}), 22)
        .await;
    assert_eq!(r["seats"][1]["device"], "d2");
    assert!(r["seats"][1].get("player_id").is_none());
    let r = host.request(json!({"type": "lobby.update", "revision": r["revision"], "lobby": "AAAAAAAAAAAAAAAAAAAAAA", "spectators": 9}), 23).await;
    assert_ne!(r["lobby"], "AAAAAAAAAAAAAAAAAAAAAA");
    assert_eq!(r["spectators"], 0);
}

#[tokio::test]
async fn revisions_bump_on_every_change_and_stale_updates_are_refused() {
    let server = start_default().await;
    let mut host = Client::connect(&server).await;
    let s = host.create_lobby("public", 2, json!([{"local": 0}])).await;
    let r1 = s["revision"].as_u64().unwrap();
    let s = host.request(json!({"type": "seat.update", "seat": 0, "ready": true, "choice": {"character": 2}}), 3).await;
    assert_eq!(s["revision"].as_u64().unwrap(), r1 + 1);
    assert_eq!(s["seats"][0]["choice"], json!({"character": 2}));
    let r = host.request(json!({"type": "lobby.update", "revision": r1, "rules": {"map": 1}}), 4).await;
    assert_eq!(code(&r), "stale_revision");
    let s = host.request(json!({"type": "lobby.update", "revision": r1 + 1, "rules": {"map": 1}}), 5).await;
    assert_eq!(s["revision"].as_u64().unwrap(), r1 + 2);
    assert_eq!(s["rules"], json!({"map": 1}));
    assert_eq!(s["seats"][0]["ready"], false, "changed rules reset every ready");
    let expected_hash = b64(&{
        use sha2::{Digest, Sha256};
        Sha256::digest(br#"{"map":1}"#).to_vec()
    });
    assert_eq!(s["rules_hash"], expected_hash);
}

#[tokio::test]
async fn list_summaries_leak_no_device_or_player_id_and_are_rate_limited() {
    let server = start_default().await;
    let (mut a, key) = Client::identified(&server, "ROBIN").await;
    let s = a.create_lobby("public", 4, json!([{"local": 0, "player_id": key.player_id()}])).await;
    let (mut p, _) = Client::identified(&server, "PRIV").await;
    p.create_lobby("private", 2, json!([{"local": 0}])).await;
    let mut c = Client::connect(&server).await;
    let r = c.request(json!({"type": "lobby.list", "game": "example-game"}), 4).await;
    let lobbies = r["lobbies"].as_array().unwrap();
    assert_eq!(lobbies.len(), 1, "private lobbies are not listed");
    let entry = lobbies[0].as_object().unwrap();
    let mut keys: Vec<&str> = entry.keys().map(String::as_str).collect();
    keys.sort();
    assert_eq!(keys, ["lobby", "name", "rules", "seats", "seats_used", "spectators"]);
    assert_eq!(entry["lobby"], s["lobby"]);
    assert_eq!(entry["name"], "ROBIN");
    assert_eq!(entry["seats_used"], 1);
    assert_eq!(entry["seats"], 4);
    let text = r.to_string();
    assert!(!text.contains(&key.player_id()));
    assert!(!text.contains("\"d1\""));
    let r = c.request(json!({"type": "lobby.list"}), 5).await;
    assert_eq!(code(&r), "rate_limited");
    // Another build sees nothing: matches only group equal game.id, version and build.
    let mut other = Client::connect_with(&server, hello("other-build")).await;
    let r = other.request(json!({"type": "lobby.list"}), 6).await;
    assert_eq!(r["lobbies"], json!([]));
    let r = other.request(json!({"type": "lobby.join", "lobby": s["lobby"], "players": [{"local": 0}]}), 7).await;
    assert_eq!(code(&r), "not_found");
}

#[tokio::test]
async fn code_joins_check_the_code_and_limit_tries() {
    let server = start_default().await;
    let mut host = Client::connect(&server).await;
    let s = host.create_lobby("private", 4, json!([{"local": 0}])).await;
    let code_value = s["code"].as_str().unwrap().to_string();
    assert!(!code_value.is_empty());
    let mut c = Client::connect(&server).await;
    let r = c.request(json!({"type": "lobby.join", "lobby": s["lobby"], "players": [{"local": 0}]}), 1).await;
    assert_eq!(code(&r), "wrong_code");
    for i in 0..4 {
        let r = c.request(json!({"type": "lobby.join", "lobby": s["lobby"], "code": "NOPE", "players": [{"local": 0}]}), 10 + i).await;
        assert_eq!(code(&r), "wrong_code");
    }
    let r = c.request(json!({"type": "lobby.join", "lobby": s["lobby"], "code": code_value, "players": [{"local": 0}]}), 20).await;
    assert_eq!(code(&r), "rate_limited", "the sixth try in a minute is refused, even with the right code");
    let mut d = Client::connect(&server).await;
    let r = d.request(json!({"type": "lobby.join", "lobby": s["lobby"], "code": code_value, "players": [{"local": 0}]}), 21).await;
    assert_eq!(r["type"], "lobby.state");
    let r = d.request(json!({"type": "lobby.join", "lobby": "AAAAAAAAAAAAAAAAAAAAAA", "players": [{"local": 0}]}), 22).await;
    assert_eq!(code(&r), "wrong_state", "already in a lobby");
    let mut e = Client::connect(&server).await;
    let r = e.request(json!({"type": "lobby.join", "lobby": "AAAAAAAAAAAAAAAAAAAAAA", "players": [{"local": 0}]}), 23).await;
    assert_eq!(code(&r), "not_found");
}

#[tokio::test]
async fn leave_kick_bots_and_host_handover() {
    let server = start_default().await;
    let mut host = Client::connect(&server).await;
    let s = host.create_lobby("public", 3, json!([{"local": 0}])).await;
    let lobby = s["lobby"].clone();
    let mut b = Client::connect(&server).await;
    b.request(json!({"type": "lobby.join", "lobby": lobby, "players": [{"local": 0}]}), 1).await;
    let s = host.recv_type("lobby.state").await;
    let r = host.request(json!({"type": "seat.bot", "seat": 2, "bot": "nobody@1", "where": "server"}), 2).await;
    assert_eq!(code(&r), "not_found", "only bots in features.server_bots");
    let s2 = host.request(json!({"type": "seat.bot", "seat": 2, "bot": "idle@1", "where": "server"}), 3).await;
    assert_eq!(s2["seats"][2], json!({"seat": 2, "kind": "bot", "device": "server", "bot": "idle@1", "name": "BOT", "ready": true}));
    let s3 = host.request(json!({"type": "seat.bot", "seat": 2, "bot": "mine@2", "where": "device"}), 4).await;
    assert_eq!(s3["seats"][2]["device"], "d1");
    assert_eq!(s3["seats"][2]["bot"], "mine@2");
    let r = host.request(json!({"type": "seat.bot", "seat": 1, "bot": "idle@1", "where": "server"}), 5).await;
    assert_eq!(code(&r), "wrong_state", "a human seat is not replaced by a bot");
    let r = host.request(json!({"type": "lobby.update", "revision": s["revision"], "seats": 2}), 6).await;
    assert_eq!(code(&r), "stale_revision");
    // Kick the guest: its device gets a last state without it.
    let k = host.request(json!({"type": "seat.kick", "seat": 1}), 7).await;
    assert_eq!(k["seats"][1]["kind"], "empty");
    loop {
        let last = b.recv_type("lobby.state").await;
        if last["seats"][1]["kind"] == "empty" {
            break;
        }
    }
    let r = b.request(json!({"type": "seat.update", "seat": 1, "ready": true}), 8).await;
    assert_eq!(code(&r), "wrong_state", "a kicked device is no longer in the lobby");
    // Rejoin, host leaves: the remaining human device becomes host.
    b.request(json!({"type": "lobby.join", "lobby": lobby, "players": [{"local": 0}]}), 9).await;
    let left = host.request(json!({"type": "lobby.leave"}), 10).await;
    assert_eq!(left["type"], "lobby.state");
    let after: Value = loop {
        let v = b.recv_type("lobby.state").await;
        if v["host"] != "d1" {
            break v;
        }
    };
    assert_eq!(after["host"], "d3", "a rejoining device gets a new handle; handles are never reused");
    assert!(after["seats"].as_array().unwrap().iter().all(|s| s["device"] != "d1"), "the leaver's seats and device bot are freed");
    // The last human leaves: the lobby is gone.
    b.request(json!({"type": "lobby.leave"}), 11).await;
    let mut probe = Client::connect(&server).await;
    assert_eq!(probe.request(json!({"type": "lobby.list"}), 12).await["lobbies"], json!([]));
}

#[tokio::test]
async fn spectators_count_and_are_capped() {
    let mut cfg = test_config();
    cfg.limits.spectators = 1;
    let server = start(cfg).await;
    let mut host = Client::connect(&server).await;
    let s = host.create_lobby("public", 2, json!([{"local": 0}])).await;
    let mut w = Client::connect(&server).await;
    let r = w.request(json!({"type": "lobby.spectate", "lobby": s["lobby"]}), 1).await;
    assert_eq!(r["spectators"], 1);
    let r = w.request(json!({"type": "seat.update", "seat": 0, "ready": true}), 2).await;
    assert_eq!(code(&r), "not_allowed");
    let mut w2 = Client::connect(&server).await;
    let r = w2.request(json!({"type": "lobby.spectate", "lobby": s["lobby"]}), 3).await;
    assert_eq!(code(&r), "lobby_full");
}

#[tokio::test]
async fn malformed_lobby_messages_get_bad_message() {
    let server = start_default().await;
    let mut c = Client::connect(&server).await;
    for (i, msg) in [
        json!({"type": "lobby.join", "lobby": 5, "players": []}),
        json!({"type": "lobby.create", "visibility": "secret", "rules": {}, "seats": 2, "players": [{"local": 0}]}),
        json!({"type": "lobby.create", "visibility": "public", "rules": {}, "seats": 0, "players": [{"local": 0}]}),
        json!({"type": "lobby.create", "visibility": "public", "rules": {}, "seats": 2, "players": [{"local": 99}]}),
        json!({"type": "lobby.create", "visibility": "public", "rules": {"big": 18014398509481984u64}, "seats": 2, "players": [{"local": 0}]}),
        json!({"type": "lobby.create", "visibility": "public", "rules": {}, "seats": 2, "players": [{"local": 0, "name": "\u{1}"}]}),
    ]
    .into_iter()
    .enumerate()
    {
        let r = c.request(msg.clone(), 40 + i as u32).await;
        assert_eq!(code(&r), "bad_message", "for {msg}");
    }
}
