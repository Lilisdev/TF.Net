//! Stage 3: queues (§6), match start and agreement (§7), server bots (§5.4), signaling (§8.1).

mod common;
use common::*;
use serde_json::json;
use std::time::Duration;

#[tokio::test]
async fn match_start_sends_prepare_with_a_fresh_decimal_seed_and_freezes_the_lobby() {
    let server = start_default().await;
    let (mut host, mut guest, s) = two_ready(&server).await;
    let (p, q) = start_match(&mut host, &mut guest, &s["revision"]).await;
    assert_eq!(p["re"], 34);
    assert_eq!(p["match"], q["match"]);
    assert_eq!(p["seed"], q["seed"]);
    let seed = p["seed"].as_str().unwrap();
    assert!(seed.parse::<u64>().is_ok() && (seed == "0" || !seed.starts_with('0')), "seed {seed}");
    assert_eq!(p["match"].as_str().unwrap().len(), 22);
    assert_eq!(p["rules"], s["rules"]);
    assert_eq!(p["rules_hash"], s["rules_hash"]);
    assert_eq!(p["seats"], s["seats"]);
    assert_eq!(p["peers"], json!([{"peer": 0, "device": "d1", "seats": [0]}, {"peer": 1, "device": "d2", "seats": [1]}]));
    for k in ["mode", "tick_hz", "input_bytes", "delay", "max_prediction", "state_every"] {
        assert!(p["input"].get(k).is_some(), "input.{k}");
    }
    assert!(p["link"]["direct"].is_boolean() && p["link"]["relay"].is_boolean());
    // Frozen: nothing in the lobby changes.
    let r = guest.request(json!({"type": "seat.update", "seat": 1, "ready": false}), 40).await;
    assert_eq!(code(&r), "wrong_state");
    let r = host.request(json!({"type": "lobby.update", "revision": s["revision"], "rules": {"x": 1}}), 41).await;
    assert_eq!(code(&r), "wrong_state");
    let r = host.request(json!({"type": "match.start", "revision": s["revision"]}), 42).await;
    assert_eq!(code(&r), "wrong_state");
    let mut late = Client::connect(&server).await;
    let r = late.request(json!({"type": "lobby.join", "lobby": s["lobby"], "players": [{"local": 0}]}), 43).await;
    assert_eq!(code(&r), "wrong_state");

    // Equal agreements: match.go with a report token for each device.
    guest.send(json!({"type": "match.ready", "match": q["match"], "agreement": agreement_for(&q, "b1")})).await;
    host.send(json!({"type": "match.ready", "match": p["match"], "agreement": agreement_for(&p, "b1")})).await;
    let g1 = host.recv_type("match.go").await;
    let g2 = guest.recv_type("match.go").await;
    assert_eq!(g1["match"], p["match"]);
    let t1 = g1["report_token"].as_str().unwrap();
    let t2 = g2["report_token"].as_str().unwrap();
    assert!(t1.len() >= 22 && t1 != t2);

    // A second match gets another seed: compare many fresh prepares.
    let (mut h2, mut g2c, s2) = two_ready(&server).await;
    let (p2, _) = start_match(&mut h2, &mut g2c, &s2["revision"]).await;
    assert_ne!(p2["seed"], p["seed"]);
    assert_ne!(p2["match"], p["match"]);
}

#[tokio::test]
async fn match_start_needs_ready_humans_and_the_current_revision() {
    let server = start_default().await;
    let mut host = Client::connect(&server).await;
    let s = host.create_lobby("public", 2, json!([{"local": 0}])).await;
    let r = host.request(json!({"type": "match.start", "revision": s["revision"]}), 1).await;
    assert_eq!(code(&r), "wrong_state", "seat 0 is not ready");
    let s = host.request(json!({"type": "seat.update", "seat": 0, "ready": true}), 2).await;
    let r = host.request(json!({"type": "match.start", "revision": s["revision"].as_u64().unwrap() - 1}), 3).await;
    assert_eq!(code(&r), "stale_revision");
    let p = host.request(json!({"type": "match.start", "revision": s["revision"]}), 4).await;
    assert_eq!(p["type"], "match.prepare", "one ready human may start alone");
    let mut guest = Client::connect(&server).await;
    let r = guest.request(json!({"type": "match.ready", "match": p["match"], "agreement": agreement_for(&p, "b1")}), 5).await;
    assert_eq!(code(&r), "not_allowed", "only peers send match.ready");
}

#[tokio::test]
async fn a_different_agreement_aborts_and_reopens_the_lobby_with_ready_false() {
    let server = start_default().await;
    let (mut host, mut guest, s) = two_ready(&server).await;
    let (p, q) = start_match(&mut host, &mut guest, &s["revision"]).await;
    host.send(json!({"type": "match.ready", "match": p["match"], "agreement": agreement_for(&p, "b1")})).await;
    guest.send(json!({"type": "match.ready", "match": q["match"], "agreement": agreement_for(&q, "other-build")})).await;
    let a = host.recv().await;
    assert_eq!(a, json!({"type": "match.abort", "match": p["match"], "reason": "agreement"}));
    let b = guest.recv_type("match.abort").await;
    assert_eq!(b["reason"], "agreement");
    let st = host.recv_type("lobby.state").await;
    assert_eq!(st["seats"][0]["ready"], false);
    assert_eq!(st["seats"][1]["ready"], false);
    assert!(st["revision"].as_u64() > s["revision"].as_u64());
    let r = guest.request(json!({"type": "seat.update", "seat": 1, "ready": true}), 9).await;
    assert_eq!(r["type"], "lobby.state", "the lobby is open again");
    assert!(host.try_recv(Duration::from_millis(300)).await.map(|m| m["type"] != "match.go").unwrap_or(true));
}

#[tokio::test]
async fn a_silent_peer_aborts_the_match_after_the_ready_timeout() {
    let mut cfg = test_config();
    cfg.timers.ready = Duration::from_millis(800);
    let server = start(cfg).await;
    let (mut host, mut guest, s) = two_ready(&server).await;
    let (p, _) = start_match(&mut host, &mut guest, &s["revision"]).await;
    host.send(json!({"type": "match.ready", "match": p["match"], "agreement": agreement_for(&p, "b1")})).await;
    let started = tokio::time::Instant::now();
    let a = host.recv_type("match.abort").await;
    assert_eq!(a["reason"], "timeout");
    assert!(started.elapsed() >= Duration::from_millis(600));
    assert_eq!(guest.recv_type("match.abort").await["reason"], "timeout");
}

#[test]
fn default_ready_timeout_is_ten_seconds() {
    assert_eq!(tfnet_server::config::Timers::default().ready, Duration::from_secs(10));
}

#[tokio::test]
async fn a_server_bot_is_a_server_peer_whose_agreement_the_server_computes() {
    let server = start_default().await;
    let mut host = Client::connect(&server).await;
    host.create_lobby("public", 3, json!([{"local": 0}])).await;
    host.request(json!({"type": "seat.bot", "seat": 1, "bot": "idle@1", "where": "server"}), 2).await;
    let s = host.request(json!({"type": "seat.update", "seat": 0, "ready": true}), 3).await;
    let p = host.request(json!({"type": "match.start", "revision": s["revision"]}), 4).await;
    assert_eq!(p["peers"], json!([{"peer": 0, "device": "d1", "seats": [0]}, {"peer": 1, "device": "server", "seats": [1]}]));
    assert_eq!(p["seats"][1]["device"], "server");
    // The host agrees: the server peer's own agreement (computed by RFC 8785) matches, so go.
    host.send(json!({"type": "match.ready", "match": p["match"], "agreement": agreement_for(&p, "b1")})).await;
    let go = host.recv().await;
    assert_eq!(go["type"], "match.go", "the server peer's agreement must equal the device's: {go}");
    assert_eq!(go["match"], p["match"]);

    // Same lobby shape, but the device claims another build: the server peer disagrees.
    let mut host2 = Client::connect(&server).await;
    host2.create_lobby("public", 2, json!([{"local": 0}])).await;
    host2.request(json!({"type": "seat.bot", "seat": 1, "bot": "idle@1", "where": "server"}), 2).await;
    let s2 = host2.request(json!({"type": "seat.update", "seat": 0, "ready": true}), 3).await;
    let p2 = host2.request(json!({"type": "match.start", "revision": s2["revision"]}), 4).await;
    host2.send(json!({"type": "match.ready", "match": p2["match"], "agreement": agreement_for(&p2, "b2")})).await;
    assert_eq!(host2.recv_type("match.abort").await["reason"], "agreement");
}

#[tokio::test]
async fn server_bots_off_hides_the_list_and_refuses_server_seats() {
    let mut cfg = test_config();
    cfg.off = vec!["server_bots".into()];
    let server = start(cfg).await;
    assert_eq!(capabilities(&server).await["features"]["server_bots"], json!([]));
    let mut host = Client::connect(&server).await;
    host.create_lobby("public", 2, json!([{"local": 0}])).await;
    let r = host.request(json!({"type": "seat.bot", "seat": 1, "bot": "idle@1", "where": "server"}), 2).await;
    assert_eq!(code(&r), "feature_off");
    let r = host.request(json!({"type": "seat.bot", "seat": 1, "bot": "mine@1", "where": "device"}), 3).await;
    assert_eq!(r["seats"][1]["device"], "d1", "device bots need no server feature");
}

#[tokio::test]
async fn signal_reaches_only_another_peer_of_the_same_match() {
    let server = start_default().await;
    let (mut host, mut guest, s) = two_ready(&server).await;
    let (p, q) = start_match(&mut host, &mut guest, &s["revision"]).await;
    let data = json!({"sdp": "v=0", "kind": "offer"});
    host.send(json!({"type": "signal", "match": p["match"], "to": 1, "data": data})).await;
    let got = guest.recv_type("signal").await;
    assert_eq!(got, json!({"type": "signal", "match": q["match"], "from": 0, "data": data}));
    host.send(json!({"type": "signal", "match": p["match"], "to": 0, "data": data, "id": 50})).await;
    let r = host.recv().await;
    assert_eq!(code(&r), "not_allowed", "not to itself: {r}");
    let r = host.request(json!({"type": "signal", "match": p["match"], "to": 7, "data": data}), 51).await;
    assert_eq!(code(&r), "not_allowed", "not to a missing peer");
    let mut outsider = Client::connect(&server).await;
    let r = outsider.request(json!({"type": "signal", "match": p["match"], "to": 0, "data": data}), 52).await;
    assert_eq!(code(&r), "not_allowed", "not from outside the match");
    // Peers of another match cannot reach into this one.
    let (mut h2, mut g2, s2) = two_ready(&server).await;
    let (p2, _) = start_match(&mut h2, &mut g2, &s2["revision"]).await;
    let r = h2.request(json!({"type": "signal", "match": p["match"], "to": 1, "data": data}), 53).await;
    assert_eq!(code(&r), "not_allowed");
    let _ = p2;
    assert!(guest.try_recv(Duration::from_millis(300)).await.is_none(), "nothing else was delivered");
}

#[tokio::test]
async fn server_bot_signal_target_is_refused() {
    let server = start_default().await;
    let mut host = Client::connect(&server).await;
    host.create_lobby("public", 2, json!([{"local": 0}])).await;
    host.request(json!({"type": "seat.bot", "seat": 1, "bot": "idle@1", "where": "server"}), 2).await;
    let s = host.request(json!({"type": "seat.update", "seat": 0, "ready": true}), 3).await;
    let p = host.request(json!({"type": "match.start", "revision": s["revision"]}), 4).await;
    let r = host.request(json!({"type": "signal", "match": p["match"], "to": 1, "data": {}}), 5).await;
    assert_eq!(code(&r), "not_allowed", "the server peer uses the relay, not WebRTC");
}

#[tokio::test]
async fn queue_matches_fifo_on_rules_hash_then_starts_a_server_hosted_match() {
    let mut cfg = test_config();
    cfg.queue_players = 2;
    let server = start(cfg).await;
    let hash_a = b64(&[1u8; 32]);
    let hash_b = b64(&[2u8; 32]);
    let mut a = Client::connect(&server).await;
    let st = a.request(json!({"type": "queue.join", "queue": "casual", "rules_hash": hash_a, "players": [{"local": 0}]}), 1).await;
    assert_eq!(st["type"], "queue.status");
    assert_eq!(st["queue"], "casual");
    assert_eq!(st["waiting_s"], 0);
    let mut b = Client::connect(&server).await;
    b.request(json!({"type": "queue.join", "queue": "casual", "rules_hash": hash_b, "players": [{"local": 0}]}), 1).await;
    let mut c = Client::connect(&server).await;
    c.request(json!({"type": "queue.join", "queue": "casual", "rules_hash": hash_a, "players": [{"local": 0}]}), 1).await;
    let la = a.recv_type("lobby.state").await;
    let lc = c.recv_type("lobby.state").await;
    assert_eq!(la["lobby"], lc["lobby"]);
    assert_eq!(la["host"], "server");
    assert_eq!(la["rules_hash"], hash_a);
    let pa = a.recv_type("match.prepare").await;
    let pc = c.recv_type("match.prepare").await;
    assert_eq!(pa["match"], pc["match"]);
    assert!(b.try_recv(Duration::from_millis(300)).await.is_none(), "different rules_hash: still waiting");
    a.send(json!({"type": "match.ready", "match": pa["match"], "agreement": agreement_for(&pa, "b1")})).await;
    c.send(json!({"type": "match.ready", "match": pc["match"], "agreement": agreement_for(&pc, "b1")})).await;
    a.recv_type("match.go").await;
    c.recv_type("match.go").await;
    // FIFO: the oldest compatible entry is matched first.
    let mut d = Client::connect(&server).await;
    d.request(json!({"type": "queue.join", "queue": "casual", "rules_hash": hash_b, "players": [{"local": 0}]}), 1).await;
    let mut e = Client::connect(&server).await;
    e.request(json!({"type": "queue.join", "queue": "casual", "rules_hash": hash_b, "players": [{"local": 0}]}), 1).await;
    let lb = b.recv_type("lobby.state").await;
    let ld = d.recv_type("lobby.state").await;
    assert_eq!(lb["lobby"], ld["lobby"]);
    assert!(e.try_recv(Duration::from_millis(300)).await.is_none(), "the newest waits");
    e.send(json!({"type": "queue.leave"})).await;
    let r = e.request(json!({"type": "queue.leave"}), 9).await;
    assert_eq!(code(&r), "wrong_state", "the first queue.leave left the queue");
}

#[tokio::test]
async fn ranked_queue_needs_identified_players_and_unknown_queues_are_not_found() {
    let server = start_default().await;
    let hash = b64(&[1u8; 32]);
    let mut anon = Client::connect(&server).await;
    let r = anon.request(json!({"type": "queue.join", "queue": "ranked", "rules_hash": hash, "players": [{"local": 0}]}), 1).await;
    assert_eq!(code(&r), "not_allowed");
    let (mut who, key) = Client::identified(&server, "LILI").await;
    let r = who
        .request(json!({"type": "queue.join", "queue": "ranked", "rules_hash": hash, "players": [{"local": 0, "player_id": key.player_id()}, {"local": 1}]}), 2)
        .await;
    assert_eq!(code(&r), "not_allowed", "a guest cannot enter a ranked queue");
    let r = who.request(json!({"type": "queue.join", "queue": "ranked", "rules_hash": hash, "players": [{"local": 0, "player_id": key.player_id()}]}), 3).await;
    assert_eq!(r["type"], "queue.status");
    let r = who.request(json!({"type": "queue.join", "queue": "ranked", "rules_hash": hash, "players": [{"local": 0, "player_id": key.player_id()}]}), 4).await;
    assert_eq!(code(&r), "wrong_state", "already queued");
    let r = anon.request(json!({"type": "queue.join", "queue": "arena", "rules_hash": hash, "players": [{"local": 0}]}), 5).await;
    assert_eq!(code(&r), "not_found");
    let r = anon.request(json!({"type": "queue.leave"}), 6).await;
    assert_eq!(code(&r), "wrong_state");

    let mut cfg = test_config();
    cfg.off = vec!["ranked".into()];
    let casual_only = start(cfg).await;
    let (mut c, k) = Client::identified(&casual_only, "LILI").await;
    let r = c.request(json!({"type": "queue.join", "queue": "ranked", "rules_hash": hash, "players": [{"local": 0, "player_id": k.player_id()}]}), 7).await;
    assert_eq!(code(&r), "not_found", "ranked is off");
}

#[tokio::test]
async fn a_peer_leaving_during_prepare_aborts_and_spectators_get_prepare() {
    let server = start_default().await;
    let (mut host, mut guest, s) = two_ready(&server).await;
    let mut watcher = Client::connect(&server).await;
    watcher.request(json!({"type": "lobby.spectate", "lobby": s["lobby"]}), 1).await;
    host.recv_type("lobby.state").await;
    guest.recv_type("lobby.state").await;
    let rev = host.request(json!({"type": "seat.update", "seat": 0, "ready": true}), 2).await["revision"].clone();
    let (p, _) = start_match(&mut host, &mut guest, &rev).await;
    let wp = watcher.recv_type("match.prepare").await;
    assert_eq!(wp["match"], p["match"], "spectators receive match.prepare without being peers");
    let r = watcher.request(json!({"type": "match.ready", "match": p["match"], "agreement": agreement_for(&p, "b1")}), 3).await;
    assert_eq!(code(&r), "not_allowed");
    guest.request(json!({"type": "lobby.leave"}), 4).await;
    assert_eq!(host.recv_type("match.abort").await["reason"], "left");
}
