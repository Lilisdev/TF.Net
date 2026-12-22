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
    assert!(p.get("re").is_none(), "match.start is answered by ok; the prepare is a broadcast");
    assert_eq!(p["match"], q["match"]);
    assert_eq!(p["self"], 0, "self is the recipient's own peer");
    assert_eq!(q["self"], 1);
    assert_eq!(p["game"], json!({"id": "example-game", "version": "1.4", "build": "b1"}));
    assert_eq!(p["input"], s["input"], "the lobby's input");
    assert_eq!(p["seed"], q["seed"]);
    let seed = p["seed"].as_str().unwrap();
    assert!(seed.parse::<u64>().is_ok() && (seed == "0" || !seed.starts_with('0')), "seed {seed}");
    assert_eq!(p["match"].as_str().unwrap().len(), 22);
    assert_eq!(p["rules"], s["rules"]);
    assert_eq!(p["rules_hash"], s["rules_hash"]);
    assert_eq!(p["seats"], s["seats"]);
    assert_eq!(
        p["peers"],
        json!([{"peer": 0, "device": "d1", "seats": [0]}, {"peer": 1, "device": "d2", "seats": [1]}])
    );
    assert_eq!(p["link"], json!({"relay": true, "direct": true}), "both devices asked for every feature");
    // Frozen: nothing in the lobby changes.
    let r = guest.request(json!({"type": "seat.update", "seat": 1, "ready": false}), 40).await;
    assert_eq!(code(&r), "wrong_state");
    // A repeated, equal match.ready is ignored; a different one is wrong_state.
    let r = host.request(json!({"type": "lobby.update", "revision": s["revision"], "rules": {"x": 1}}), 41).await;
    assert_eq!(code(&r), "wrong_state");
    let r = host.request(json!({"type": "match.start", "revision": s["revision"]}), 42).await;
    assert_eq!(code(&r), "wrong_state");
    let mut late = Client::connect(&server).await;
    let r = late.request(json!({"type": "lobby.join", "lobby": s["lobby"], "players": [{"local": 0}]}), 43).await;
    assert_eq!(code(&r), "wrong_state");

    // Equal agreements: match.go with a report token for each device.
    let ok = guest
        .request(json!({"type": "match.ready", "match": q["match"], "agreement": agreement_for(&q, "b1")}), 44)
        .await;
    assert_eq!(ok["type"], "ok");
    let again = guest
        .request(json!({"type": "match.ready", "match": q["match"], "agreement": agreement_for(&q, "b1")}), 45)
        .await;
    assert_eq!(again["type"], "ok", "an equal repeat is ignored");
    let other = guest
        .request(json!({"type": "match.ready", "match": q["match"], "agreement": agreement_for(&q, "b9")}), 46)
        .await;
    assert_eq!(code(&other), "wrong_state", "a different repeat is refused");
    host.send(json!({"type": "match.ready", "match": p["match"], "agreement": agreement_for(&p, "b1")})).await;
    let g1 = host.recv_type("match.go").await;
    let g2 = guest.recv_type("match.go").await;
    assert_eq!(g1["match"], p["match"]);
    let t1 = g1["report_token"].as_str().unwrap();
    let t2 = g2["report_token"].as_str().unwrap();
    assert!(unb64(t1).len() == 24 && t1 != t2);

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
    let s = host.act(json!({"type": "seat.update", "seat": 0, "ready": true}), 2).await;
    let r = host.request(json!({"type": "match.start", "revision": s["revision"].as_u64().unwrap() - 1}), 3).await;
    assert_eq!(code(&r), "stale_revision");
    let p = start_alone(&mut host, &s["revision"]).await;
    assert_eq!(p["type"], "match.prepare", "one ready human may start alone");
    let mut guest = Client::connect(&server).await;
    let r = guest
        .request(json!({"type": "match.ready", "match": p["match"], "agreement": agreement_for(&p, "b1")}), 5)
        .await;
    assert_eq!(code(&r), "wrong_state", "an idle device sends no match.ready");
}

#[tokio::test]
async fn a_different_agreement_aborts_and_reopens_the_lobby_with_ready_false() {
    let server = start_default().await;
    let (mut host, mut guest, s) = two_ready(&server).await;
    let (p, q) = start_match(&mut host, &mut guest, &s["revision"]).await;
    host.send(json!({"type": "match.ready", "match": p["match"], "agreement": agreement_for(&p, "b1")})).await;
    guest
        .send(json!({"type": "match.ready", "match": q["match"], "agreement": agreement_for(&q, "other-build")}))
        .await;
    let a = host.recv().await;
    assert_eq!(a, json!({"type": "match.abort", "match": p["match"], "reason": "agreement"}));
    let b = guest.recv_type("match.abort").await;
    assert_eq!(b["reason"], "agreement");
    let st = host.recv_type("lobby.state").await;
    assert_eq!(st["seats"][0]["ready"], false);
    assert_eq!(st["seats"][1]["ready"], false);
    assert!(st["revision"].as_u64() > s["revision"].as_u64());
    let r = guest.request(json!({"type": "seat.update", "seat": 1, "ready": true}), 9).await;
    assert_eq!(r["type"], "ok", "the lobby is open again");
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
    host.act(json!({"type": "seat.bot", "seat": 1, "bot": "idle@1", "where": "server"}), 2).await;
    let s = host.act(json!({"type": "seat.update", "seat": 0, "ready": true}), 3).await;
    let p = start_alone(&mut host, &s["revision"]).await;
    assert_eq!(
        p["peers"],
        json!([{"peer": 0, "device": "d1", "seats": [0]}, {"peer": 1, "device": "server", "seats": [1]}])
    );
    assert_eq!(p["seats"][1]["device"], "server");
    // The host agrees: the server peer's own agreement (computed by RFC 8785) matches, so go.
    host.send(json!({"type": "match.ready", "match": p["match"], "agreement": agreement_for(&p, "b1")})).await;
    let go = host.recv().await;
    assert_eq!(go["type"], "match.go", "the server peer's agreement must equal the device's: {go}");
    assert_eq!(go["match"], p["match"]);

    // Same lobby shape, but the device claims another build: the server peer disagrees.
    let mut host2 = Client::connect(&server).await;
    host2.create_lobby("public", 2, json!([{"local": 0}])).await;
    host2.act(json!({"type": "seat.bot", "seat": 1, "bot": "idle@1", "where": "server"}), 2).await;
    let s2 = host2.act(json!({"type": "seat.update", "seat": 0, "ready": true}), 3).await;
    let p2 = start_alone(&mut host2, &s2["revision"]).await;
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
    let r = host.act(json!({"type": "seat.bot", "seat": 1, "bot": "mine@1", "where": "device"}), 3).await;
    assert_eq!(r["seats"][1]["device"], "d1", "device bots need no server feature");
}

#[tokio::test]
async fn signal_reaches_only_another_peer_of_the_same_match() {
    let server = start_default().await;
    let (mut host, mut guest, s) = two_ready(&server).await;
    let (p, q, _, _) = play(&mut host, &mut guest, &s["revision"]).await;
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
    assert_eq!(code(&r), "wrong_state", "an idle device sends no signal");
    // Peers of another match cannot reach into this one.
    let (mut h2, mut g2, s2) = two_ready(&server).await;
    let (p2, _, _, _) = play(&mut h2, &mut g2, &s2["revision"]).await;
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
    host.act(json!({"type": "seat.bot", "seat": 1, "bot": "idle@1", "where": "server"}), 2).await;
    let s = host.act(json!({"type": "seat.update", "seat": 0, "ready": true}), 3).await;
    let p = start_alone(&mut host, &s["revision"]).await;
    host.send(json!({"type": "match.ready", "match": p["match"], "agreement": agreement_for(&p, "b1")})).await;
    host.recv_type("match.go").await;
    let r = host.request(json!({"type": "signal", "match": p["match"], "to": 1, "data": {}}), 5).await;
    assert_eq!(code(&r), "not_allowed", "the server peer uses the relay, not WebRTC");
}

#[tokio::test]
async fn queue_matches_fifo_on_rules_then_starts_a_server_hosted_match() {
    let mut cfg = test_config();
    cfg.queue_players = 2;
    cfg.timers.queue_status = Duration::from_millis(500);
    let server = start(cfg).await;
    let rules_a = json!({"map": 1});
    let rules_b = json!({"map": 2});
    let mut a = Client::connect(&server).await;
    let st = a
        .request(json!({"type": "queue.join", "queue": "casual", "rules": rules_a, "players": [{"local": 0}]}), 1)
        .await;
    assert_eq!(st["type"], "queue.status");
    assert_eq!(st["queue"], "casual");
    assert_eq!(st["waiting_s"], 0);
    let again = a.recv_type("queue.status").await;
    assert!(again.get("re").is_none(), "the repeated status is no answer");
    let mut b = Client::connect(&server).await;
    b.request(json!({"type": "queue.join", "queue": "casual", "rules": rules_b, "players": [{"local": 0}]}), 1).await;
    // Another build waits apart even with the same rules.
    let mut other = Client::connect_with(&server, hello("b2")).await;
    other
        .request(json!({"type": "queue.join", "queue": "casual", "rules": rules_a, "players": [{"local": 0}]}), 1)
        .await;
    let mut c = Client::connect(&server).await;
    c.request(json!({"type": "queue.join", "queue": "casual", "rules": rules_a, "players": [{"local": 0}]}), 1).await;
    let la = a.recv_type("lobby.state").await;
    let lc = c.recv_type("lobby.state").await;
    assert_eq!(la["lobby"], lc["lobby"]);
    assert_eq!(la["host"], "server");
    assert_eq!(la["rules"], rules_a, "the queue lobby carries the rules");
    assert_eq!(la["input"], capabilities(&server).await["features"]["queues"][0]["input"], "the queue's input");
    let pa = a.recv_type("match.prepare").await;
    let pc = c.recv_type("match.prepare").await;
    assert_eq!(pa["match"], pc["match"]);
    assert!(other.try_recv(Duration::from_millis(300)).await.is_none_or(|m| m["type"] == "queue.status"));
    a.send(json!({"type": "match.ready", "match": pa["match"], "agreement": agreement_for(&pa, "b1")})).await;
    c.send(json!({"type": "match.ready", "match": pc["match"], "agreement": agreement_for(&pc, "b1")})).await;
    a.recv_type("match.go").await;
    c.recv_type("match.go").await;
    // FIFO: the oldest compatible entry is matched first.
    let mut d = Client::connect(&server).await;
    d.request(json!({"type": "queue.join", "queue": "casual", "rules": rules_b, "players": [{"local": 0}]}), 1).await;
    let mut e = Client::connect(&server).await;
    e.request(json!({"type": "queue.join", "queue": "casual", "rules": rules_b, "players": [{"local": 0}]}), 1).await;
    let lb = b.recv_type("lobby.state").await;
    let ld = d.recv_type("lobby.state").await;
    assert_eq!(lb["lobby"], ld["lobby"]);
    let ok = e.request(json!({"type": "queue.leave"}), 9).await;
    assert_eq!(ok["type"], "ok", "the newest still waits and may leave");
    let r = e.request(json!({"type": "queue.leave"}), 10).await;
    assert_eq!(code(&r), "wrong_state", "the first queue.leave left the queue");
    let r = b.request(json!({"type": "queue.leave"}), 11).await;
    assert_eq!(code(&r), "wrong_state", "after the lobby was made");
}

#[tokio::test]
async fn rated_queue_needs_identified_players_and_unknown_queues_are_not_found() {
    let server = start_default().await;
    let rules = json!({"map": 1});
    let mut anon = Client::connect(&server).await;
    let r = anon
        .request(json!({"type": "queue.join", "queue": "ranked", "rules": rules, "players": [{"local": 0}]}), 1)
        .await;
    assert_eq!(code(&r), "not_allowed");
    let (mut who, _) = Client::identified(&server, "LILI").await;
    let r = who
        .request(json!({"type": "queue.join", "queue": "ranked", "rules": rules, "players": [{"local": 0, "identified": true}, {"local": 1}]}), 2)
        .await;
    assert_eq!(code(&r), "not_allowed", "a guest cannot enter a rated queue");
    let r = who.request(json!({"type": "queue.join", "queue": "ranked", "rules": {"big": 9007199254740992u64}, "players": [{"local": 0, "identified": true}]}), 3).await;
    assert_eq!(code(&r), "bad_rules", "rules must be hashable");
    let r = who.request(json!({"type": "queue.join", "queue": "ranked", "rules": rules, "players": [{"local": 0, "identified": true}]}), 4).await;
    assert_eq!(r["type"], "queue.status");
    let r = anon
        .request(json!({"type": "queue.join", "queue": "arena", "rules": rules, "players": [{"local": 0}]}), 5)
        .await;
    assert_eq!(code(&r), "not_found");
    let r = anon.request(json!({"type": "queue.leave"}), 6).await;
    assert_eq!(code(&r), "wrong_state");

    let mut cfg = test_config();
    cfg.off = vec!["ranked".into()];
    let casual_only = start(cfg).await;
    let (mut c, _) = Client::identified(&casual_only, "LILI").await;
    let r = c.request(json!({"type": "queue.join", "queue": "ranked", "rules": rules, "players": [{"local": 0, "identified": true}]}), 7).await;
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
    let rev = host.act(json!({"type": "seat.update", "seat": 0, "ready": true}), 2).await["revision"].clone();
    let (p, _) = start_match(&mut host, &mut guest, &rev).await;
    let wp = watcher.recv_type("match.prepare").await;
    assert_eq!(wp["match"], p["match"], "spectators receive match.prepare without being peers");
    assert_eq!(wp["self"], json!(null), "a spectator is no peer");
    let r = watcher
        .request(json!({"type": "match.ready", "match": p["match"], "agreement": agreement_for(&p, "b1")}), 3)
        .await;
    assert_eq!(code(&r), "not_allowed");
    guest.request(json!({"type": "lobby.leave"}), 4).await;
    assert_eq!(host.recv_type("match.abort").await["reason"], "left");
}

#[tokio::test]
async fn link_direct_needs_every_device_to_ask_for_direct() {
    let server = start_default().await;
    let mut host = Client::connect(&server).await;
    let s = host.create_lobby("public", 2, json!([{"local": 0}])).await;
    let mut h = hello("b1");
    h["features"] = json!(["lobbies", "relay"]);
    let mut private = Client::connect_with(&server, h).await;
    assert_eq!(private.welcome["features"], json!(["lobbies", "relay"]));
    private.request(json!({"type": "lobby.join", "lobby": s["lobby"], "players": [{"local": 0}]}), 1).await;
    host.act(json!({"type": "seat.update", "seat": 0, "ready": true}), 2).await;
    let st = private.act(json!({"type": "seat.update", "seat": 1, "ready": true}), 3).await;
    let (p, q) = start_match(&mut host, &mut private, &st["revision"]).await;
    assert_eq!(p["link"], json!({"relay": true, "direct": false}), "one device left out direct");
    assert_eq!(q["link"], p["link"]);
}
