//! The shared test vectors in protocols/vectors/vectors.json.

mod common;
use common::*;
use tfnet_server::canonical::canonical;
use tfnet_server::ids;

#[test]
fn identify_vector_verifies_and_derives_the_player_id() {
    let v = vectors()["identify"].clone();
    let server_id = v["server_id"].as_str().unwrap();
    let mut sid = [0u8; 16];
    for i in 0..16 {
        sid[i] = u8::from_str_radix(&server_id[2 * i..2 * i + 2], 16).unwrap();
    }
    let challenge = unb64(v["challenge"].as_str().unwrap());
    let key = unb64(v["key"].as_str().unwrap());
    let sig = unb64(v["signature"].as_str().unwrap());
    let mut signed = b"tfnet1/identify".to_vec();
    signed.extend_from_slice(&sid);
    signed.extend_from_slice(&challenge);
    assert_eq!(signed, unb64(v["signed_bytes"].as_str().unwrap()));
    let pid = tfnet_server::keys::verify_identify(&sid, &challenge, &key, &sig);
    assert_eq!(pid.as_deref(), Some(v["player_id"].as_str().unwrap()));
    assert_eq!(ids::key_id(&key), v["player_id"]);
    // Any flipped bit breaks it.
    let mut bad = sig.clone();
    bad[10] ^= 1;
    assert!(tfnet_server::keys::verify_identify(&sid, &challenge, &key, &bad).is_none());
    let mut other_challenge = challenge.clone();
    other_challenge[0] ^= 1;
    assert!(tfnet_server::keys::verify_identify(&sid, &other_challenge, &key, &sig).is_none());
}

#[test]
fn card_vector_server_id_is_the_key_hash() {
    let v = vectors()["card"].clone();
    let card: serde_json::Value = serde_json::from_slice(&unb64(v["envelope"]["card"].as_str().unwrap())).unwrap();
    let key = unb64(card["key"].as_str().unwrap());
    assert_eq!(key.len(), 65);
    assert_eq!(ids::key_id(&key), v["server_id"]);
}

#[test]
fn rules_hash_vector_uses_rfc8785() {
    let v = vectors()["rules_hash"].clone();
    let bytes = canonical(&v["rules"]).unwrap();
    assert_eq!(String::from_utf8(bytes.clone()).unwrap(), v["canonical"]);
    assert_eq!(ids::b64(&ids::sha256(&[&bytes])), v["rules_hash"]);
}

#[test]
fn agreement_vector_canonical_form_and_hash() {
    let v = vectors()["agreement"].clone();
    let bytes = canonical(&v["object"]).unwrap();
    assert_eq!(String::from_utf8(bytes.clone()).unwrap(), v["canonical"]);
    assert_eq!(ids::b64(&ids::sha256(&[b"tfnet1/match\n", &bytes])), v["agreement"]);
}

#[test]
fn match_tag_vector_is_the_first_four_bytes_of_the_match_hash() {
    let v = vectors()["datagram_input"].clone();
    let tag = &ids::sha256(&[v["match"].as_str().unwrap().as_bytes()])[..4];
    assert_eq!(ids::hex(tag), v["match_tag"]);
}

#[test]
fn server_agreement_function_reproduces_the_vector_and_covers_peers() {
    use tfnet_server::{agreement, agreement_object};
    let v = vectors()["agreement"].clone();
    let mut prepare = v["object"].clone();
    prepare["type"] = serde_json::json!("match.prepare");
    let object = agreement_object(1, &prepare);
    assert_eq!(object, v["object"], "the agreement object takes exactly the §7 members");
    assert_eq!(agreement(&object).as_deref(), Some(v["agreement"].as_str().unwrap()));
    let mut swapped = object.clone();
    swapped["peers"] = v["with_peers_swapped"]["peers"].clone();
    assert_eq!(agreement(&swapped).as_deref(), Some(v["with_peers_swapped"]["agreement"].as_str().unwrap()));
}

#[test]
fn canonical_refused_vector_is_refused_by_the_hashable_parser() {
    for text in vectors()["canonical_refused"].as_array().unwrap() {
        let text = text.as_str().unwrap();
        assert!(tfnet_server::canonical::parse_hashable(text).is_err(), "{text} must be refused");
    }
    assert!(tfnet_server::canonical::parse_hashable("[9007199254740991]").is_ok());
}

#[test]
fn server_proof_vector_verifies_over_nonce_and_ws_hash() {
    let v = vectors()["server_proof"].clone();
    let key = unb64(v["key"].as_str().unwrap());
    let nonce = unb64(v["nonce"].as_str().unwrap());
    let ws = v["ws"].as_str().unwrap();
    assert_eq!(ids::key_id(&key), v["server_id"]);
    assert_eq!(tfnet_server::keys::server_proof_bytes(&nonce, ws), unb64(v["signed_bytes"].as_str().unwrap()));
    let proof = unb64(v["proof"].as_str().unwrap());
    assert!(tfnet_server::keys::verify_server_proof(&key, &nonce, ws, &proof));
    assert!(!tfnet_server::keys::verify_server_proof(&key, &nonce, "wss://other.example/tfnet/1", &proof));
}
