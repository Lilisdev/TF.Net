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
    let wrong =
        key.sign_identify("00000000000000000000000000000000", &unb64(other.welcome["challenge"].as_str().unwrap()));
    let r = other
        .request(json!({"type": "identify", "key": b64(&key.public()), "name": "LILI", "signature": b64(&wrong)}), 4)
        .await;
    assert_eq!(code(&r), "bad_signature");
    // The vector's key with its signature belongs to another server and challenge.
    let v = vectors()["identify"].clone();
    let r = other
        .request(json!({"type": "identify", "key": v["key"], "name": "LILI", "signature": v["signature"]}), 5)
        .await;
    assert_eq!(code(&r), "bad_signature");
    let r = other.request(json!({"type": "identify", "key": "AAAA", "name": "", "signature": "AAAA"}), 6).await;
    assert_eq!(code(&r), "bad_message");
}

#[tokio::test]
async fn a_new_session_for_the_same_player_replaces_the_older_one() {
    let server = start_default().await;
    let (mut first, key) = Client::identified(&server, "LILI").await;
    first.create_lobby("public", 2, json!([{"local": 0, "identified": true}])).await;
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
    let r = b2.act(json!({"type": "seat.update", "seat": 1, "ready": true}), 6).await;
    assert_eq!(r["seats"][1]["ready"], true, "the resumed session still owns its seat");

    // The old secret no longer resumes anything.
    let mut h = hello("b1");
    h["resume"] = session;
    let mut stale = Client::connect_with(&server, h).await;
    assert!(stale.try_recv(Duration::from_millis(300)).await.is_none(), "an old secret resumes nothing");
    let r = stale.request(json!({"type": "seat.update", "seat": 1, "ready": false}), 7).await;
    assert_eq!(code(&r), "wrong_state", "a fresh session is idle: seat.update is outside its state");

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
        .create_lobby("public", 4, json!([{"local": 0, "identified": true}, {"local": 1}, {"local": 2, "name": "KIM"}]))
        .await;
    assert_eq!(s["you"], "d1");
    assert_eq!(s["input"], test_input());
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

    // `identified` needs a proven identity; a claimed player_id is ignored (an unknown member).
    let mut b = Client::connect(&server).await;
    let r = b
        .request(json!({"type": "lobby.join", "lobby": s["lobby"], "players": [{"local": 0, "identified": true}]}), 3)
        .await;
    assert_eq!(code(&r), "not_allowed");
    let r =
        b.request(json!({"type": "lobby.join", "lobby": s["lobby"], "players": [{"local": 0}, {"local": 0}]}), 4).await;
    assert_eq!(code(&r), "bad_message");
    let r =
        b.request(json!({"type": "lobby.join", "lobby": s["lobby"], "players": [{"local": 0}, {"local": 1}]}), 5).await;
    assert_eq!(code(&r), "lobby_full");
    let r = b
        .request(
            json!({"type": "lobby.join", "lobby": s["lobby"], "players": [{"local": 3, "player_id": key.player_id()}]}),
            6,
        )
        .await;
    assert_eq!(r["seats"][3]["device"], "d2");
    assert!(r["seats"][3].get("player_id").is_none(), "a claimed player_id does not make a guest identified");
    assert_eq!(r["revision"], 2);
    assert_eq!(r["you"], "d2");
    assert_eq!(r["re"], 6);
    let st = a.recv_type("lobby.state").await;
    assert_eq!(st["revision"], 2, "every member gets the full state");
    assert_eq!(st["you"], "d1", "you is per recipient");
    assert!(st.get("re").is_none(), "only the answer carries re");
    // Two identified local players on one device: refused.
    let (mut c, _) = Client::identified(&server, "KIM").await;
    let r = c
        .request(json!({"type": "lobby.join", "lobby": s["lobby"], "players": [{"local": 0, "identified": true}, {"local": 1, "identified": true}]}), 7)
        .await;
    assert_eq!(code(&r), "not_allowed");
}

#[tokio::test]
async fn ownership_table_is_enforced_with_not_allowed() {
    let server = start_default().await;
    let mut host = Client::connect(&server).await;
    let s = host.create_lobby("public", 3, json!([{"local": 0}])).await;
    let mut guest = Client::connect(&server).await;
    let s = guest.request(json!({"type": "lobby.join", "lobby": s["lobby"], "players": [{"local": 0}]}), 3).await;
    assert_eq!(s["you"], "d2");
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
        .act(json!({"type": "seat.update", "seat": 1, "ready": true, "device": "d1", "player_id": "00000000000000000000000000000000"}), 22)
        .await;
    assert_eq!(r["seats"][1]["device"], "d2");
    assert!(r["seats"][1].get("player_id").is_none());
    let rev = host.recv_type("lobby.state").await["revision"].clone();
    let r = host
        .act(json!({"type": "lobby.update", "revision": rev, "lobby": "AAAAAAAAAAAAAAAAAAAAAA", "spectators": 9}), 23)
        .await;
    assert_ne!(r["lobby"], "AAAAAAAAAAAAAAAAAAAAAA");
    assert_eq!(r["spectators"], 0);
    // A guest seat's name belongs to its device; an identified seat's name is the player's.
    let r = guest.act(json!({"type": "seat.update", "seat": 1, "name": "ZED"}), 24).await;
    assert_eq!(r["seats"][1]["name"], "ZED");
}

#[tokio::test]
async fn revisions_bump_on_every_change_and_stale_updates_are_refused() {
    let mut cfg = test_config();
    cfg.limits.seats = 64;
    let server = start(cfg).await;
    let mut host = Client::connect(&server).await;
    let s = host.create_lobby("public", 2, json!([{"local": 0}])).await;
    let r1 = s["revision"].as_u64().unwrap();
    let s = host.act(json!({"type": "seat.update", "seat": 0, "ready": true, "choice": {"character": 2}}), 3).await;
    assert_eq!(s["revision"].as_u64().unwrap(), r1 + 1);
    assert_eq!(s["seats"][0]["choice"], json!({"character": 2}));
    let r = host.request(json!({"type": "lobby.update", "revision": r1, "rules": {"map": 1}}), 4).await;
    assert_eq!(code(&r), "stale_revision");
    let s = host.act(json!({"type": "lobby.update", "revision": r1 + 1, "rules": {"map": 1}}), 5).await;
    assert_eq!(s["revision"].as_u64().unwrap(), r1 + 2);
    assert_eq!(s["rules"], json!({"map": 1}));
    assert_eq!(s["seats"][0]["ready"], false, "changed rules reset every ready");
    let expected_hash = b64(&{
        use sha2::{Digest, Sha256};
        Sha256::digest(br#"{"map":1}"#).to_vec()
    });
    assert_eq!(s["rules_hash"], expected_hash);
    // A new input and a new seat count reset ready too.
    let s = host.act(json!({"type": "seat.update", "seat": 0, "ready": true}), 6).await;
    let mut input = test_input();
    input["delay"] = json!(3);
    let s = host.act(json!({"type": "lobby.update", "revision": s["revision"], "input": input}), 7).await;
    assert_eq!(s["input"]["delay"], 3);
    assert_eq!(s["seats"][0]["ready"], false, "a new input resets ready");
    let s = host.act(json!({"type": "seat.update", "seat": 0, "ready": true}), 8).await;
    let s = host.act(json!({"type": "lobby.update", "revision": s["revision"], "seats": 3}), 9).await;
    assert_eq!(s["seats"].as_array().unwrap().len(), 3);
    assert_eq!(s["seats"][0]["ready"], false, "a new seat count resets ready");
    // Bad inputs: wrong neutral size, lockstep with prediction, one tick over 1200 bytes.
    let rev = s["revision"].clone();
    for (i, bad) in [
        json!({"mode": "rollback", "tick_hz": 60, "input_bytes": 4, "neutral": "AAA", "delay": 2, "max_prediction": 8, "state_every": 60}),
        json!({"mode": "lockstep", "tick_hz": 60, "input_bytes": 4, "neutral": "AAAAAA", "delay": 2, "max_prediction": 8, "state_every": 60}),
        json!({"mode": "rollback", "tick_hz": 60, "input_bytes": 64, "neutral": "A".repeat(86), "delay": 2, "max_prediction": 8, "state_every": 60}),
    ]
    .into_iter()
    .enumerate()
    {
        let mut msg = json!({"type": "lobby.update", "revision": rev, "input": bad});
        if i == 2 {
            // 33 + 18 × 64 = 1185 fits; 19 seats (1249) do not. limits.seats is raised for this server.
            msg["seats"] = json!(19);
        }
        let r = host.request(msg, 20 + i as u32).await;
        assert_eq!(code(&r), "bad_input", "input {i}");
    }
}

#[tokio::test]
async fn list_summaries_leak_no_device_or_player_id_and_are_rate_limited() {
    let server = start_default().await;
    let (mut a, key) = Client::identified(&server, "ROBIN").await;
    let s = a.create_lobby("public", 4, json!([{"local": 0, "identified": true}])).await;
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
    assert!(r["retry_after_s"].as_u64().is_some_and(|s| (1..=2).contains(&s)), "{r}");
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
    assert!(
        code_value.len() >= 6 && code_value.bytes().all(|c| b"ABCDEFGHJKMNPQRSTUVWXYZ23456789".contains(&c)),
        "{code_value}"
    );
    let mut c = Client::connect(&server).await;
    let r = c.request(json!({"type": "lobby.join", "lobby": s["lobby"], "players": [{"local": 0}]}), 1).await;
    assert_eq!(code(&r), "wrong_code");
    for i in 0..4 {
        let r = c
            .request(
                json!({"type": "lobby.join", "lobby": s["lobby"], "code": "NOPE", "players": [{"local": 0}]}),
                10 + i,
            )
            .await;
        assert_eq!(code(&r), "wrong_code");
    }
    let r = c
        .request(json!({"type": "lobby.join", "lobby": s["lobby"], "code": code_value, "players": [{"local": 0}]}), 20)
        .await;
    assert_eq!(code(&r), "rate_limited", "the sixth try in a minute is refused, even with the right code");
    assert!(r["retry_after_s"].as_u64().is_some_and(|s| (1..=60).contains(&s)), "{r}");
    let mut d = Client::connect(&server).await;
    let r = d
        .request(json!({"type": "lobby.join", "lobby": s["lobby"], "code": code_value, "players": [{"local": 0}]}), 21)
        .await;
    assert_eq!(r["type"], "lobby.state");
    let r = d
        .request(json!({"type": "lobby.join", "lobby": "AAAAAAAAAAAAAAAAAAAAAA", "players": [{"local": 0}]}), 22)
        .await;
    assert_eq!(code(&r), "wrong_state", "already in a lobby");
    // The host draws a new code: the old one stops working.
    let joined = host.recv_type("lobby.state").await;
    let st = host.act(json!({"type": "lobby.update", "revision": joined["revision"], "new_code": true}), 23).await;
    let fresh = st["code"].as_str().unwrap();
    assert_ne!(fresh, code_value);
    assert_eq!(st["code"], d.recv_type("lobby.state").await["code"], "every member sees the code");
    let mut e = Client::connect(&server).await;
    let r = e
        .request(json!({"type": "lobby.join", "lobby": "AAAAAAAAAAAAAAAAAAAAAA", "players": [{"local": 0}]}), 24)
        .await;
    assert_eq!(code(&r), "not_found");
    let r = e
        .request(json!({"type": "lobby.join", "lobby": s["lobby"], "code": code_value, "players": [{"local": 0}]}), 25)
        .await;
    assert_eq!(code(&r), "wrong_code", "the old code no longer opens the lobby");
}

#[tokio::test]
async fn code_tries_are_capped_per_lobby_across_sessions() {
    let server = start_default().await;
    let mut host = Client::connect(&server).await;
    let s = host.create_lobby("private", 2, json!([{"local": 0}])).await;
    let mut refused = None;
    for i in 0..5u32 {
        let mut c = Client::connect(&server).await;
        for j in 0..5u32 {
            let r = c
                .request(
                    json!({"type": "lobby.join", "lobby": s["lobby"], "code": "NOPE22", "players": [{"local": 0}]}),
                    10 * i + j,
                )
                .await;
            if code(&r) == "rate_limited" {
                refused.get_or_insert((i, j));
            }
        }
    }
    assert_eq!(refused, Some((4, 0)), "the 21st try on one lobby in a minute is refused, whoever sends it");
}

#[tokio::test]
async fn leave_kick_clear_bots_and_host_handover() {
    let server = start_default().await;
    let mut host = Client::connect(&server).await;
    let s = host.create_lobby("public", 4, json!([{"local": 0}])).await;
    let lobby = s["lobby"].clone();
    let mut b = Client::connect(&server).await;
    b.request(json!({"type": "lobby.join", "lobby": lobby, "players": [{"local": 0}, {"local": 1}]}), 1).await;
    let s = host.recv_type("lobby.state").await;
    let r = host.request(json!({"type": "seat.bot", "seat": 3, "bot": "nobody@1", "where": "server"}), 2).await;
    assert_eq!(code(&r), "not_found", "only bots in features.server_bots");
    let s2 = host.act(json!({"type": "seat.bot", "seat": 3, "bot": "idle@1", "where": "server"}), 3).await;
    assert_eq!(
        s2["seats"][3],
        json!({"seat": 3, "kind": "bot", "device": "server", "bot": "idle@1", "name": "BOT", "ready": true})
    );
    let s3 = host.act(json!({"type": "seat.bot", "seat": 3, "bot": "mine@2", "where": "device"}), 4).await;
    assert_eq!(s3["seats"][3]["device"], "d1");
    assert_eq!(s3["seats"][3]["bot"], "mine@2");
    let r = host.request(json!({"type": "seat.bot", "seat": 1, "bot": "idle@1", "where": "server"}), 5).await;
    assert_eq!(code(&r), "wrong_state", "a human seat is not replaced by a bot");
    // seat.clear empties a bot seat, not a human one.
    let r = host.request(json!({"type": "seat.clear", "seat": 1}), 6).await;
    assert_eq!(code(&r), "wrong_state");
    let r = b.request(json!({"type": "seat.clear", "seat": 3}), 7).await;
    assert_eq!(code(&r), "not_allowed", "only the host clears seats");
    let c = host.act(json!({"type": "seat.clear", "seat": 3}), 8).await;
    assert_eq!(c["seats"][3], json!({"seat": 3, "kind": "empty"}));
    // The lobby shrinks only over empty seats.
    let r = host.request(json!({"type": "lobby.update", "revision": c["revision"], "seats": 2}), 9).await;
    assert_eq!(code(&r), "wrong_state");
    let r = host.request(json!({"type": "lobby.update", "revision": s["revision"], "seats": 3}), 10).await;
    assert_eq!(code(&r), "stale_revision");
    let c = host.act(json!({"type": "lobby.update", "revision": c["revision"], "seats": 3}), 11).await;
    assert_eq!(c["seats"].as_array().unwrap().len(), 3);
    // Kicking one seat of a device frees all of its seats; it hears lobby.left{kicked}.
    let ok = host.request(json!({"type": "seat.kick", "seat": 2}), 12).await;
    assert_eq!(ok["type"], "ok");
    let k = host.recv_type("lobby.state").await;
    assert_eq!(k["seats"][1]["kind"], "empty");
    assert_eq!(k["seats"][2]["kind"], "empty");
    let left = b.recv_type("lobby.left").await;
    assert_eq!(left, json!({"type": "lobby.left", "lobby": lobby, "reason": "kicked"}));
    let r = b.request(json!({"type": "seat.update", "seat": 1, "ready": true}), 13).await;
    assert_eq!(code(&r), "wrong_state", "a kicked device is idle again");
    // Rejoin; a third device joins; the host leaves: the lowest handle with a human seat is host.
    b.request(json!({"type": "lobby.join", "lobby": lobby, "players": [{"local": 0}]}), 14).await;
    let mut c3 = Client::connect(&server).await;
    c3.request(json!({"type": "lobby.join", "lobby": lobby, "players": [{"local": 0}]}), 15).await;
    let ok = host.request(json!({"type": "lobby.leave"}), 16).await;
    assert_eq!(ok["type"], "ok");
    assert_eq!(host.recv_type("lobby.left").await["reason"], "left");
    let after: Value = loop {
        let v = c3.recv_type("lobby.state").await;
        if v["host"] != "d1" {
            break v;
        }
    };
    assert_eq!(after["host"], "d3", "a rejoining device gets a new handle (d3), lower than d4");
    assert_eq!(after["you"], "d4");
    assert!(after["seats"].as_array().unwrap().iter().all(|s| s["device"] != "d1"), "the leaver's seats are freed");
    // The last humans leave: the lobby is gone.
    b.request(json!({"type": "lobby.leave"}), 17).await;
    c3.request(json!({"type": "lobby.leave"}), 18).await;
    let mut probe = Client::connect(&server).await;
    assert_eq!(probe.request(json!({"type": "lobby.list"}), 19).await["lobbies"], json!([]));
}

#[tokio::test]
async fn messages_outside_their_state_get_wrong_state() {
    let server = start_default().await;
    let mut idle = Client::connect(&server).await;
    for (i, msg) in [
        json!({"type": "lobby.leave"}),
        json!({"type": "queue.leave"}),
        json!({"type": "match.start", "revision": 1}),
        json!({"type": "seat.update", "seat": 0, "ready": true}),
        json!({"type": "match.ready", "match": "AAAAAAAAAAAAAAAAAAAAAA", "agreement": b64(&[0u8; 32])}),
    ]
    .into_iter()
    .enumerate()
    {
        let r = idle.request(msg.clone(), 1 + i as u32).await;
        assert_eq!(code(&r), "wrong_state", "idle sent {msg}");
    }
    // In a lobby: no identify, no lobby.create, no queue.join.
    let (mut member, key) = Client::identified(&server, "LILI").await;
    member.create_lobby("public", 2, json!([{"local": 0}])).await;
    let challenge = unb64(member.welcome["challenge"].as_str().unwrap());
    let sig = key.sign_identify(&server.server_id, &challenge);
    let r = member
        .request(json!({"type": "identify", "key": b64(&key.public()), "name": "LILI", "signature": b64(&sig)}), 10)
        .await;
    assert_eq!(code(&r), "wrong_state", "identify only outside lobbies and queues");
    let r = member
        .request(json!({"type": "queue.join", "queue": "casual", "rules": {}, "players": [{"local": 0}]}), 11)
        .await;
    assert_eq!(code(&r), "wrong_state");
    let r = member.request(json!({"type": "lobby.list"}), 12).await;
    assert_eq!(code(&r), "wrong_state");
    // Queued: only queue.leave.
    let mut q = Client::connect(&server).await;
    q.request(json!({"type": "queue.join", "queue": "casual", "rules": {"m": 1}, "players": [{"local": 0}]}), 20).await;
    let r = q.request(json!({"type": "lobby.list"}), 21).await;
    assert_eq!(code(&r), "wrong_state");
    let r = q.request(json!({"type": "queue.leave"}), 22).await;
    assert_eq!(r["type"], "ok");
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
    assert_eq!(r["you"], json!(null), "a spectator has no handle");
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
        json!({"type": "lobby.create", "visibility": "secret", "rules": {}, "input": test_input(), "seats": 2, "players": [{"local": 0}]}),
        json!({"type": "lobby.create", "visibility": "public", "rules": {}, "input": test_input(), "seats": 0, "players": [{"local": 0}]}),
        json!({"type": "lobby.create", "visibility": "public", "rules": {}, "input": test_input(), "seats": 2, "players": [{"local": 99}]}),
        json!({"type": "lobby.create", "visibility": "public", "rules": {}, "input": test_input(), "seats": 2, "players": [{"local": 0, "name": "\u{1}"}]}),
        json!({"type": "lobby.create", "visibility": "public", "rules": {}, "input": test_input(), "seats": 2, "players": [{"local": 0, "name": "A\u{202e}B"}]}),
        json!({"type": "lobby.create", "visibility": "public", "rules": {}, "seats": 2, "players": [{"local": 0}]}),
    ]
    .into_iter()
    .enumerate()
    {
        let r = c.request(msg.clone(), 40 + i as u32).await;
        assert_eq!(code(&r), "bad_message", "for {msg}");
    }
}

#[tokio::test]
async fn rules_that_are_not_hashable_json_are_refused() {
    let server = start_default().await;
    let mut c = Client::connect(&server).await;
    let input = test_input().to_string();
    // The canonical_refused vector: duplicate names, a lone surrogate, a non-finite number, an integer
    // beyond 2^53 - 1. The first three make the message itself invalid I-JSON (bad_message); the last
    // is valid JSON that cannot be hashed exactly (bad_rules).
    let refused = vectors()["canonical_refused"].as_array().unwrap().clone();
    let mut codes = Vec::new();
    for (i, text) in refused.iter().enumerate() {
        let msg = format!(
            r#"{{"type":"lobby.create","id":{},"visibility":"public","rules":{},"input":{input},"seats":2,"players":[{{"local":0}}]}}"#,
            60 + i,
            text.as_str().unwrap()
        );
        c.send_text(msg).await;
        let r = c.recv().await;
        codes.push(code(&r));
    }
    assert_eq!(codes, ["bad_message", "bad_message", "bad_message", "bad_rules"]);
    let r = c
        .request(json!({"type": "lobby.create", "visibility": "public", "rules": {"n": 9007199254740991u64}, "input": test_input(), "seats": 2, "players": [{"local": 0}]}), 70)
        .await;
    assert_eq!(r["type"], "lobby.state", "2^53 - 1 is still exact: {r}");
}
