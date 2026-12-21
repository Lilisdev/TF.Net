//! Stage 4: UDP relay (§8.2), TURN (§8.3), end of match and ratings (§10), reports, leaderboard (§11).

mod common;
use common::*;
use serde_json::json;
use std::time::Duration;

const SHORT: Duration = Duration::from_millis(400);

async fn ticket(c: &mut Client, match_id: &serde_json::Value, id: u32) -> Vec<u8> {
    let t = c.request(json!({"type": "relay.open", "match": match_id}), id).await;
    assert_eq!(t["type"], "relay.ticket", "{t}");
    assert_eq!(t["match"], *match_id);
    assert!(t["expires_s"].as_u64().unwrap() > 0);
    let token = unb64(t["token"].as_str().unwrap());
    assert_eq!(token.len(), 16);
    token
}

#[tokio::test]
async fn relay_binds_on_hello_and_forwards_data_with_the_sender_prefix() {
    let server = start_default().await;
    let relay = server.relay.expect("relay runs");
    let (mut host, mut guest, s) = two_ready(&server).await;
    let (p, _, _, _) = play(&mut host, &mut guest, &s["revision"]).await;
    let ta = ticket(&mut host, &p["match"], 60).await;
    let tb = ticket(&mut guest, &p["match"], 61).await;
    let caps = capabilities(&server).await;
    assert_eq!(caps["features"]["relay"], true);
    let a = udp().await;
    let b = udp().await;

    // HELLO is answered with the bare header, no larger than what was sent.
    let hello_a = relay_dgram(1, &ta, &[]);
    a.send_to(&hello_a, relay).await.unwrap();
    let echo = udp_recv(&a, WAIT).await.expect("HELLO answered");
    assert_eq!(echo, hello_a);
    b.send_to(&relay_dgram(1, &tb, &[]), relay).await.unwrap();
    udp_recv(&b, WAIT).await.expect("HELLO answered");

    let payload = b"\x01\x01\xaa\xbb\xcc\xdd\x00payload";
    let data = relay_dgram(2, &ta, &[&[1u8][..], payload].concat());
    a.send_to(&data, relay).await.unwrap();
    let got = udp_recv(&b, WAIT).await.expect("DATA forwarded");
    assert_eq!(&got[..5], &[0x54, 0x4E, 1, 2, 0], "prefix 0x544E 01 02 and the sender peer");
    assert_eq!(&got[5..], payload);
    assert!(got.len() <= data.len(), "never more bytes than received");

    // The token is bound: the same token from another address is ignored.
    let thief = udp().await;
    thief.send_to(&relay_dgram(2, &ta, &[&[1u8][..], b"stolen"].concat()), relay).await.unwrap();
    thief.send_to(&relay_dgram(1, &ta, &[]), relay).await.unwrap();
    assert!(udp_recv(&b, SHORT).await.is_none(), "nothing forwarded from an unbound address");
    assert!(udp_recv(&thief, SHORT).await.is_none(), "no HELLO answer to an unbound address");

    // Malformed datagrams are dropped: magic, version, type, unknown token, over 1200 bytes, to self.
    let mut bad_magic = data.clone();
    bad_magic[0] = 0;
    let mut bad_version = data.clone();
    bad_version[2] = 2;
    let mut bad_type = data.clone();
    bad_type[3] = 9;
    let unknown = relay_dgram(2, &[7u8; 16], &[1, 1, 2, 3]);
    let huge = relay_dgram(2, &ta, &[&[1u8][..], &vec![0u8; 1200]].concat());
    let to_self = relay_dgram(2, &ta, &[0, 1, 2, 3]);
    for d in [bad_magic, bad_version, bad_type, unknown, huge, to_self] {
        a.send_to(&d, relay).await.unwrap();
    }
    assert!(udp_recv(&b, SHORT).await.is_none(), "malformed datagrams are not forwarded");
    assert!(udp_recv(&a, Duration::from_millis(100)).await.is_none());

    // Exactly 1200 bytes still passes.
    let max = relay_dgram(2, &ta, &[&[1u8][..], &vec![5u8; 1200 - 21]].concat());
    assert_eq!(max.len(), 1200);
    a.send_to(&max, relay).await.unwrap();
    assert_eq!(udp_recv(&b, WAIT).await.unwrap().len(), 5 + 1200 - 21);

    // BYE releases the token.
    a.send_to(&relay_dgram(3, &ta, &[]), relay).await.unwrap();
    tokio::time::sleep(Duration::from_millis(100)).await;
    a.send_to(&data, relay).await.unwrap();
    assert!(udp_recv(&b, SHORT).await.is_none(), "a token is dead after BYE");
}

#[tokio::test]
async fn relay_tickets_are_for_peers_only_and_a_new_ticket_replaces_the_old_one() {
    let server = start_default().await;
    let relay = server.relay.unwrap();
    let (mut host, mut guest, s) = two_ready(&server).await;
    let (p, _, _, _) = play(&mut host, &mut guest, &s["revision"]).await;
    let mut outsider = Client::connect(&server).await;
    let r = outsider.request(json!({"type": "relay.open", "match": p["match"]}), 1).await;
    assert_eq!(code(&r), "not_allowed");
    let r = outsider.request(json!({"type": "relay.open", "match": "AAAAAAAAAAAAAAAAAAAAAA"}), 2).await;
    assert_eq!(code(&r), "not_found");
    let old = ticket(&mut host, &p["match"], 3).await;
    let new = ticket(&mut host, &p["match"], 4).await;
    assert_ne!(old, new);
    let tb = ticket(&mut guest, &p["match"], 5).await;
    let (a, b) = (udp().await, udp().await);
    b.send_to(&relay_dgram(1, &tb, &[]), relay).await.unwrap();
    udp_recv(&b, WAIT).await.unwrap();
    a.send_to(&relay_dgram(1, &old, &[]), relay).await.unwrap();
    assert!(udp_recv(&a, SHORT).await.is_none(), "the replaced token is dead");
    a.send_to(&relay_dgram(1, &new, &[]), relay).await.unwrap();
    udp_recv(&a, WAIT).await.unwrap();
    a.send_to(&relay_dgram(2, &new, &[1, 9]), relay).await.unwrap();
    assert_eq!(udp_recv(&b, WAIT).await.unwrap(), vec![0x54, 0x4E, 1, 2, 0, 9]);
}

#[tokio::test]
async fn relay_rate_per_token_caps_datagrams_per_second() {
    let server = start_default().await;
    let relay = server.relay.unwrap();
    let (mut host, mut guest, s) = two_ready(&server).await;
    let (p, _, _, _) = play(&mut host, &mut guest, &s["revision"]).await;
    let ta = ticket(&mut host, &p["match"], 3).await;
    let tb = ticket(&mut guest, &p["match"], 4).await;
    let (a, b) = (udp().await, udp().await);
    a.send_to(&relay_dgram(1, &ta, &[]), relay).await.unwrap();
    udp_recv(&a, WAIT).await.unwrap();
    b.send_to(&relay_dgram(1, &tb, &[]), relay).await.unwrap();
    udp_recv(&b, WAIT).await.unwrap();
    let counter = tokio::spawn(async move {
        let mut n = 0usize;
        while udp_recv(&b, Duration::from_millis(500)).await.is_some() {
            n += 1;
        }
        n
    });
    let d = relay_dgram(2, &ta, &[1, 7]);
    for _ in 0..1300 {
        a.send_to(&d, relay).await.unwrap();
    }
    let n = counter.await.unwrap();
    assert!(n <= 1000, "{n} datagrams forwarded in one second; the limit is 1000");
    assert!(n >= 500, "only {n} forwarded");
}

#[tokio::test]
async fn the_idle_bot_answers_through_the_relay_with_zero_inputs_and_no_amplification() {
    let server = start_default().await;
    let relay = server.relay.unwrap();
    let mut host = Client::connect(&server).await;
    host.create_lobby("public", 2, json!([{"local": 0}])).await;
    host.request(json!({"type": "seat.bot", "seat": 1, "bot": "idle@1", "where": "server"}), 2).await;
    let s = host.request(json!({"type": "seat.update", "seat": 0, "ready": true}), 3).await;
    let p = host.request(json!({"type": "match.start", "revision": s["revision"]}), 4).await;
    host.send(json!({"type": "match.ready", "match": p["match"], "agreement": agreement_for(&p, "b1")})).await;
    host.recv_type("match.go").await;
    let t = ticket(&mut host, &p["match"], 5).await;
    let a = udp().await;
    a.send_to(&relay_dgram(1, &t, &[]), relay).await.unwrap();
    udp_recv(&a, WAIT).await.unwrap();
    use sha2::{Digest, Sha256};
    let tag = Sha256::digest(p["match"].as_str().unwrap().as_bytes());
    let input_bytes = p["input"]["input_bytes"].as_u64().unwrap() as usize;
    // INPUT from peer 0: first_tick 0, 3 ticks, one seat.
    let mut input = vec![1u8, 1, tag[0], tag[1], tag[2], tag[3], 0, 0, 0, 0, 0, 3];
    input.extend(std::iter::repeat_n(0x11u8, 3 * input_bytes));
    let d = relay_dgram(2, &t, &[&[1u8][..], &input].concat());
    a.send_to(&d, relay).await.unwrap();
    let mut got = Vec::new();
    while let Some(x) = udp_recv(&a, SHORT).await {
        got.push(x);
    }
    let total: usize = got.iter().map(Vec::len).sum();
    assert!(total <= d.len(), "{total} bytes answered to {}", d.len());
    let inp = got.iter().find(|g| g[6] == 1).expect("an INPUT from the bot");
    assert_eq!(&inp[..5], &[0x54, 0x4E, 1, 2, 1], "from peer 1, the server peer");
    assert_eq!(&inp[5..7], &[1, 1]);
    assert_eq!(&inp[7..11], &tag[..4]);
    assert_eq!(inp[11], 1, "datagram from = bot peer");
    assert_eq!(&inp[12..16], &[0, 0, 0, 0]);
    assert!(inp[16] >= 1);
    assert!(inp[17..].iter().all(|b| *b == 0), "the idle bot sends neutral inputs");
    assert_eq!(inp[17..].len(), inp[16] as usize * input_bytes);
    // PING gets PONG with the same nonce and time.
    let ping = [&[1u8, 4][..], &tag[..4], &[0], &[1, 2, 3, 4, 5, 6, 7, 8]].concat();
    a.send_to(&relay_dgram(2, &t, &[&[1u8][..], &ping].concat()), relay).await.unwrap();
    let pong = udp_recv(&a, WAIT).await.unwrap();
    assert_eq!(pong[6], 5);
    assert_eq!(&pong[12..], &[1, 2, 3, 4, 5, 6, 7, 8]);
    // A wrong match tag is dropped.
    let mut wrong = input.clone();
    wrong[2] ^= 0xff;
    a.send_to(&relay_dgram(2, &t, &[&[1u8][..], &wrong].concat()), relay).await.unwrap();
    assert!(udp_recv(&a, SHORT).await.is_none());
}

#[tokio::test]
async fn turn_credentials_follow_the_rest_convention() {
    use hmac::{Hmac, Mac};
    let mut cfg = test_config();
    cfg.turn_secret = Some("s3cret".into());
    cfg.turn_urls = vec!["turns:turn.example:5349?transport=tcp".into()];
    let server = start(cfg).await;
    assert_eq!(capabilities(&server).await["features"]["turn"], true);
    let (mut host, mut guest, s) = two_ready(&server).await;
    let (p, _, _, _) = play(&mut host, &mut guest, &s["revision"]).await;
    let c = host.request(json!({"type": "turn.request", "match": p["match"]}), 70).await;
    assert_eq!(c["type"], "turn.credentials");
    assert_eq!(c["urls"], json!(["turns:turn.example:5349?transport=tcp"]));
    let ttl = c["ttl_s"].as_u64().unwrap();
    assert!(ttl >= 1 && ttl <= 600);
    let username = c["username"].as_str().unwrap();
    let (expiry, m) = username.split_once(':').unwrap();
    assert_eq!(m, p["match"].as_str().unwrap());
    let now = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).unwrap().as_secs();
    let expiry: u64 = expiry.parse().unwrap();
    assert!(expiry > now && expiry <= now + 600 + 2);
    let mut mac = Hmac::<sha1::Sha1>::new_from_slice(b"s3cret").unwrap();
    mac.update(username.as_bytes());
    use base64::Engine;
    let expected = base64::engine::general_purpose::STANDARD.encode(mac.finalize().into_bytes());
    assert_eq!(c["credential"], expected);
    let mut outsider = Client::connect(&server).await;
    let r = outsider.request(json!({"type": "turn.request", "match": p["match"]}), 71).await;
    assert_eq!(code(&r), "not_allowed");

    let plain = start_default().await;
    assert_eq!(capabilities(&plain).await["features"]["turn"], false, "no secret: turn reads off");
    let mut c = Client::connect(&plain).await;
    let r = c.request(json!({"type": "turn.request", "match": p["match"]}), 72).await;
    assert_eq!(code(&r), "feature_off");
}

#[tokio::test]
async fn agreeing_results_end_the_match_unrated_outside_ranked_and_the_lobby_reopens() {
    let server = start_default().await;
    let (mut host, mut guest, s) = two_ready(&server).await;
    let (p, _, _, _) = play(&mut host, &mut guest, &s["revision"]).await;
    let scores = json!([{"seat": 0, "score": 5}, {"seat": 1, "score": 3}]);
    host.send(result(&p["match"], scores.clone(), json!({"winner": 0}))).await;
    guest.send(result(&p["match"], scores.clone(), json!({"winner": 0}))).await;
    let end = host.recv_type("match.end").await;
    assert_eq!(end["match"], p["match"]);
    assert_eq!(end["outcome"], json!({"winner": 0}));
    assert_eq!(end["scores"], scores);
    assert_eq!(end["rated"], false);
    assert!(end.get("disputed").is_none());
    assert_eq!(guest.recv_type("match.end").await, end);
    let st = host.recv_type("lobby.state").await;
    assert_eq!(st["seats"][0]["ready"], false);
    assert_eq!(st["seats"][1]["ready"], false);
    let r = host.request(json!({"type": "seat.update", "seat": 0, "ready": true}), 9).await;
    assert_eq!(r["type"], "lobby.state", "the lobby is open again");
    let r = host.request(result(&p["match"], scores, json!({"winner": 0})), 10).await;
    assert_eq!(code(&r), "not_found", "the match is over");
}

#[tokio::test]
async fn differing_results_make_the_match_disputed_and_unrated() {
    let server = start_default().await;
    let (mut host, mut guest, s) = two_ready(&server).await;
    let (p, _, _, _) = play(&mut host, &mut guest, &s["revision"]).await;
    host.send(result(&p["match"], json!([{"seat": 0, "score": 5}, {"seat": 1, "score": 3}]), json!({"winner": 0}))).await;
    guest.send(result(&p["match"], json!([{"seat": 0, "score": 3}, {"seat": 1, "score": 5}]), json!({"winner": 1}))).await;
    let end = host.recv_type("match.end").await;
    assert_eq!(end["disputed"], true);
    assert_eq!(end["rated"], false);
    assert!(end.get("outcome").is_none() && end.get("scores").is_none(), "no side's result is taken");
}

async fn ranked_pair(server: &Server, names: (&str, &str)) -> (Client, Client, PlayerKey, PlayerKey, serde_json::Value, serde_json::Value) {
    let hash = b64(&[3u8; 32]);
    let (mut a, ka) = Client::identified(server, names.0).await;
    let (mut b, kb) = Client::identified(server, names.1).await;
    a.request(json!({"type": "queue.join", "queue": "ranked", "rules_hash": hash, "players": [{"local": 0, "player_id": ka.player_id()}]}), 1).await;
    b.request(json!({"type": "queue.join", "queue": "ranked", "rules_hash": hash, "players": [{"local": 0, "player_id": kb.player_id()}]}), 1).await;
    let pa = a.recv_type("match.prepare").await;
    let pb = b.recv_type("match.prepare").await;
    a.send(json!({"type": "match.ready", "match": pa["match"], "agreement": agreement_for(&pa, "b1")})).await;
    b.send(json!({"type": "match.ready", "match": pb["match"], "agreement": agreement_for(&pb, "b1")})).await;
    a.recv_type("match.go").await;
    b.recv_type("match.go").await;
    (a, b, ka, kb, pa, pb)
}

fn seat_of(prepare: &serde_json::Value, player_id: &str) -> u64 {
    prepare["seats"].as_array().unwrap().iter().find(|s| s["player_id"] == player_id).unwrap()["seat"].as_u64().unwrap()
}

#[tokio::test]
async fn ranked_matches_with_two_agreeing_humans_are_rated_with_glicko2_and_persisted() {
    let cfg = test_config();
    let data = cfg.data_dir.clone();
    let server = start(cfg).await;
    let (mut a, mut b, ka, kb, pa, _) = ranked_pair(&server, ("LILI", "ROBIN")).await;
    let (sa, sb) = (seat_of(&pa, &ka.player_id()), seat_of(&pa, &kb.player_id()));
    let scores = json!([{"seat": sa, "score": 5}, {"seat": sb, "score": 1}]);
    a.send(result(&pa["match"], scores.clone(), json!({"winner": sa}))).await;
    b.send(result(&pa["match"], scores.clone(), json!({"winner": sa}))).await;
    let end = a.recv_type("match.end").await;
    assert_eq!(end["rated"], true);
    // Glicko-2 from 1500/350 for one win between two new players: 1662.3 / 290.3.
    let file: serde_json::Value = serde_json::from_slice(&std::fs::read(data.join("ratings.json")).unwrap()).unwrap();
    let ra = &file["players"][ka.player_id()]["ratings"]["ranked"];
    let rb = &file["players"][kb.player_id()]["ratings"]["ranked"];
    assert!((ra["rating"].as_f64().unwrap() - 1662.3).abs() < 0.1, "{ra}");
    assert!((rb["rating"].as_f64().unwrap() - 1337.7).abs() < 0.1, "{rb}");
    assert!((ra["deviation"].as_f64().unwrap() - 290.3).abs() < 0.1, "{ra}");
    assert_eq!(ra["matches"], 1);

    let mut viewer = Client::connect(&server).await;
    let lb = viewer.request(json!({"type": "leaderboard.get", "queue": "ranked", "offset": 0, "count": 10}), 80).await;
    assert_eq!(lb["type"], "leaderboard");
    assert_eq!(lb["queue"], "ranked");
    let rows = lb["rows"].as_array().unwrap();
    assert_eq!(rows.len(), 2);
    assert_eq!(rows[0]["rank"], 1);
    assert_eq!(rows[0]["player_id"], ka.player_id());
    assert_eq!(rows[0]["name"], "LILI");
    assert_eq!(rows[1]["player_id"], kb.player_id());
    assert_eq!(rows[1]["matches"], 1);
    let r = viewer.request(json!({"type": "leaderboard.get", "queue": "ranked"}), 81).await;
    assert_eq!(code(&r), "rate_limited");
    let prof = viewer.request(json!({"type": "profile.get", "player_id": kb.player_id()}), 82).await;
    assert_eq!(prof["type"], "profile");
    assert_eq!(prof["name"], "ROBIN");
    assert!((prof["ratings"]["ranked"]["rating"].as_f64().unwrap() - 1337.7).abs() < 0.1);
    let r = viewer.request(json!({"type": "profile.get", "player_id": "00000000000000000000000000000000"}), 83).await;
    assert_eq!(code(&r), "not_found");

    // Ratings survive a restart.
    let mut cfg = test_config();
    cfg.data_dir = data;
    let again = start(cfg).await;
    let mut v2 = Client::connect(&again).await;
    let prof = v2.request(json!({"type": "profile.get", "player_id": ka.player_id()}), 84).await;
    assert!((prof["ratings"]["ranked"]["rating"].as_f64().unwrap() - 1662.3).abs() < 0.1);
}

#[tokio::test]
async fn a_ranked_match_with_one_result_is_not_rated() {
    let mut cfg = test_config();
    cfg.timers.results = Duration::from_millis(600);
    let data = cfg.data_dir.clone();
    let server = start(cfg).await;
    let (mut a, mut b, ka, kb, pa, _) = ranked_pair(&server, ("LILI", "ROBIN")).await;
    let (sa, sb) = (seat_of(&pa, &ka.player_id()), seat_of(&pa, &kb.player_id()));
    a.send(result(&pa["match"], json!([{"seat": sa, "score": 5}, {"seat": sb, "score": 1}]), json!({"winner": sa}))).await;
    let end = a.recv_type("match.end").await;
    assert_eq!(end["rated"], false, "a single device cannot rate a match");
    assert_eq!(end["outcome"], json!({"winner": sa}));
    assert_eq!(b.recv_type("match.end").await["rated"], false);
    assert!(!data.join("ratings.json").exists());
}

#[tokio::test]
async fn a_ranked_dispute_is_not_rated() {
    let cfg = test_config();
    let data = cfg.data_dir.clone();
    let server = start(cfg).await;
    let (mut a, mut b, ka, kb, pa, _) = ranked_pair(&server, ("LILI", "ROBIN")).await;
    let (sa, sb) = (seat_of(&pa, &ka.player_id()), seat_of(&pa, &kb.player_id()));
    a.send(result(&pa["match"], json!([{"seat": sa, "score": 5}, {"seat": sb, "score": 1}]), json!({"winner": sa}))).await;
    b.send(result(&pa["match"], json!([{"seat": sa, "score": 1}, {"seat": sb, "score": 5}]), json!({"winner": sb}))).await;
    let end = a.recv_type("match.end").await;
    assert_eq!(end["disputed"], true);
    assert_eq!(end["rated"], false);
    assert!(!data.join("ratings.json").exists());
}

#[tokio::test]
async fn bot_seats_never_rate_and_lobby_matches_are_unrated() {
    let cfg = test_config();
    let data = cfg.data_dir.clone();
    let server = start(cfg).await;
    let (mut a, ka) = Client::identified(&server, "LILI").await;
    let s = a.create_lobby("public", 3, json!([{"local": 0, "player_id": ka.player_id()}])).await;
    let (mut b, kb) = Client::identified(&server, "ROBIN").await;
    b.request(json!({"type": "lobby.join", "lobby": s["lobby"], "players": [{"local": 0, "player_id": kb.player_id()}]}), 1).await;
    a.request(json!({"type": "seat.bot", "seat": 2, "bot": "idle@1", "where": "server"}), 2).await;
    a.request(json!({"type": "seat.update", "seat": 0, "ready": true}), 3).await;
    let s = b.request(json!({"type": "seat.update", "seat": 1, "ready": true}), 4).await;
    let (p, _, _, _) = play(&mut a, &mut b, &s["revision"]).await;
    assert_eq!(p["peers"].as_array().unwrap().len(), 3);
    let scores = json!([{"seat": 0, "score": 1}, {"seat": 1, "score": 2}, {"seat": 2, "score": 9}]);
    a.send(result(&p["match"], scores.clone(), json!({"winner": 2}))).await;
    b.send(result(&p["match"], scores.clone(), json!({"winner": 2}))).await;
    let end = a.recv_type("match.end").await;
    assert_eq!(end["rated"], false);
    assert!(!data.join("ratings.json").exists(), "no rating changes");
}

#[tokio::test]
async fn reports_take_a_single_use_bearer_token_and_a_size_cap() {
    let mut cfg = test_config();
    cfg.limits.report_bytes = 1000;
    let data = cfg.data_dir.clone();
    let server = start(cfg).await;
    let caps = capabilities(&server).await;
    assert_eq!(caps["limits"]["report_bytes"], 1000);
    assert!(caps["limits"]["report_days"].as_u64().unwrap() > 0);
    let (mut host, mut guest, s) = two_ready(&server).await;
    let (_, _, g1, g2) = play(&mut host, &mut guest, &s["revision"]).await;
    let t1 = g1["report_token"].as_str().unwrap().to_string();
    let t2 = g2["report_token"].as_str().unwrap().to_string();
    let bearer = |t: &str| format!("Bearer {t}");
    let (st, _, _) = http(server.http, "POST", "/tfnet/1/report", &[], b"log").await;
    assert_eq!(st, 401, "no token");
    let (st, _, _) = http(server.http, "POST", "/tfnet/1/report", &[("authorization", &bearer("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"))], b"log").await;
    assert_eq!(st, 401, "unknown token");
    let (st, _, _) = http(server.http, "POST", "/tfnet/1/report", &[("authorization", &bearer(&t1))], &[0u8; 1001]).await;
    assert_eq!(st, 413, "over limits.report_bytes");
    let (st, _, _) = http(server.http, "POST", "/tfnet/1/report", &[("authorization", &bearer(&t1))], b"replay bytes").await;
    assert!(st == 204 || st == 200, "a fitting report is stored: {st}");
    let (st, _, _) = http(server.http, "POST", "/tfnet/1/report", &[("authorization", &bearer(&t1))], b"again").await;
    assert_eq!(st, 401, "one report per device and match");
    let (st, _, _) = http(server.http, "POST", "/tfnet/1/report", &[("authorization", &bearer(&t2))], &[7u8; 1000]).await;
    assert!(st == 204 || st == 200, "the other device has its own token: {st}");
    let stored: Vec<_> = std::fs::read_dir(data.join("reports")).unwrap().collect();
    assert_eq!(stored.len(), 2);
}

#[tokio::test]
async fn a_peer_gone_for_good_is_announced_and_the_others_can_still_finish() {
    let mut cfg = test_config();
    cfg.timers.resume = Duration::from_millis(500);
    let server = start(cfg).await;
    let (mut host, mut guest, s) = two_ready(&server).await;
    let (p, _, _, _) = play(&mut host, &mut guest, &s["revision"]).await;
    drop(guest);
    let lost = host.recv_type("match.peer_lost").await;
    assert_eq!(lost, json!({"type": "match.peer_lost", "match": p["match"], "peer": 1}));
    host.send(result(&p["match"], json!([{"seat": 0, "score": 1}]), json!({"winner": 0}))).await;
    let end = host.recv_type("match.end").await;
    assert_eq!(end["rated"], false);
    assert_eq!(end["outcome"], json!({"winner": 0}));
}

#[tokio::test]
async fn a_resumed_peer_gets_its_match_back_with_its_report_token() {
    let mut cfg = test_config();
    cfg.timers.resume = Duration::from_secs(5);
    let server = start(cfg).await;
    let (mut host, mut guest, s) = two_ready(&server).await;
    let (p, _, _, g2) = play(&mut host, &mut guest, &s["revision"]).await;
    let secret = guest.welcome["session"].clone();
    drop(guest);
    tokio::time::sleep(Duration::from_millis(200)).await;
    let mut h = hello("b1");
    h["resume"] = secret;
    let mut back = Client::connect_with(&server, h).await;
    back.recv_type("lobby.state").await;
    let prep = back.recv_type("match.prepare").await;
    assert_eq!(prep["match"], p["match"]);
    let go = back.recv_type("match.go").await;
    assert_eq!(go["report_token"], g2["report_token"]);
}

#[tokio::test]
async fn leaderboard_and_profile_validate_their_requests() {
    let server = start_default().await;
    let mut c = Client::connect(&server).await;
    let r = c.request(json!({"type": "leaderboard.get", "queue": "ranked", "count": 101}), 1).await;
    assert_eq!(code(&r), "bad_message");
    let r = c.request(json!({"type": "leaderboard.get", "queue": "arena"}), 2).await;
    assert_eq!(code(&r), "not_found");
    let r = c.request(json!({"type": "profile.get", "player_id": "XYZ"}), 3).await;
    assert_eq!(code(&r), "bad_message");
    let mut d = Client::connect(&server).await;
    let r = d.request(json!({"type": "leaderboard.get", "queue": "casual"}), 4).await;
    assert_eq!(r["rows"], json!([]));
}

#[tokio::test]
async fn match_results_are_only_taken_from_peers_of_a_running_match() {
    let server = start_default().await;
    let (mut host, mut guest, s) = two_ready(&server).await;
    let (p, _) = start_match(&mut host, &mut guest, &s["revision"]).await;
    let r = host.request(result(&p["match"], json!([]), json!(null)), 1).await;
    let _ = &mut guest;
    assert_eq!(code(&r), "wrong_state", "no result before match.go");
    let mut outsider = Client::connect(&server).await;
    let r = outsider.request(result(&p["match"], json!([]), json!(null)), 2).await;
    assert_eq!(code(&r), "not_allowed");
    let r = host.request(json!({"type": "match.result", "match": p["match"], "tick": 1, "outcome": 1, "scores": [{"seat": 0, "score": "x"}], "state_hash": "AA"}), 3).await;
    assert_eq!(code(&r), "bad_message");
}

#[tokio::test]
async fn a_relay_that_cannot_bind_reads_off() {
    let taken = std::net::UdpSocket::bind("127.0.0.1:0").unwrap();
    let mut cfg = test_config();
    cfg.relay_udp = taken.local_addr().unwrap();
    let server = start(cfg).await;
    let f = capabilities(&server).await["features"].clone();
    assert_eq!(f["relay"], false);
    assert_eq!(f["server_bots"], json!([]), "server bots need the relay");
    let mut c = Client::connect(&server).await;
    let r = c.request(json!({"type": "relay.open", "match": "AAAAAAAAAAAAAAAAAAAAAA"}), 1).await;
    assert_eq!(code(&r), "feature_off");
}
