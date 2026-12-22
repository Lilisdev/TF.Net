//! Random identifiers, base64url and the hashes TF.Net names.

use base64::engine::general_purpose::{STANDARD, URL_SAFE_NO_PAD};
use base64::Engine;
use rand::rngs::OsRng;
use rand::RngCore;
use sha2::{Digest, Sha256};

pub fn random_bytes<const N: usize>() -> [u8; N] {
    let mut b = [0u8; N];
    OsRng.fill_bytes(&mut b);
    b
}

pub fn b64(bytes: &[u8]) -> String {
    URL_SAFE_NO_PAD.encode(bytes)
}

pub fn b64_decode(text: &str) -> Option<Vec<u8>> {
    URL_SAFE_NO_PAD.decode(text).ok()
}

/// Decodes base64url and refuses non-canonical text (unused trailing bits set), as §2 requires.
pub fn b64_decode_canonical(text: &str) -> Option<Vec<u8>> {
    let bytes = b64_decode(text)?;
    (b64(&bytes) == text).then_some(bytes)
}

pub fn b64_std(bytes: &[u8]) -> String {
    STANDARD.encode(bytes)
}

/// A `lobby` or `match` ID: 22-character base64url of 16 random bytes.
pub fn uid() -> String {
    b64(&random_bytes::<16>())
}

pub fn is_uid(text: &str) -> bool {
    text.len() == 22 && text.bytes().all(|c| c.is_ascii_alphanumeric() || c == b'-' || c == b'_')
}

pub fn hex(bytes: &[u8]) -> String {
    use std::fmt::Write;
    bytes.iter().fold(String::with_capacity(bytes.len() * 2), |mut s, b| {
        let _ = write!(s, "{b:02x}");
        s
    })
}

pub fn is_hex128(text: &str) -> bool {
    text.len() == 32 && text.bytes().all(|c| matches!(c, b'0'..=b'9' | b'a'..=b'f'))
}

pub fn sha256(parts: &[&[u8]]) -> [u8; 32] {
    let mut h = Sha256::new();
    for p in parts {
        h.update(p);
    }
    h.finalize().into()
}

/// `server_id` / `player_id`: the first 16 bytes of SHA-256 of a 65-byte public key, in hex.
pub fn key_id(public_key: &[u8]) -> String {
    hex(&sha256(&[public_key])[..16])
}

/// A CSPRNG seed as a decimal string (§7).
pub fn seed() -> String {
    u64::from_be_bytes(random_bytes::<8>()).to_string()
}

/// The §5.1 code alphabet: no look-alike letters or digits.
pub const CODE_ALPHABET: &[u8] = b"ABCDEFGHJKMNPQRSTUVWXYZ23456789";
/// 6 characters of 31: about 29.7 bits.
pub const CODE_LENGTH: usize = 6;

/// A private lobby code drawn uniformly (bytes ≥ 248 are redrawn, so no character is favoured).
pub fn lobby_code() -> String {
    let mut code = String::with_capacity(CODE_LENGTH);
    let limit = 256 - 256 % CODE_ALPHABET.len();
    while code.len() < CODE_LENGTH {
        for b in random_bytes::<16>() {
            if (b as usize) < limit && code.len() < CODE_LENGTH {
                code.push(CODE_ALPHABET[b as usize % CODE_ALPHABET.len()] as char);
            }
        }
    }
    code
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn lobby_codes_use_six_characters_of_the_alphabet() {
        for _ in 0..200 {
            let code = lobby_code();
            assert_eq!(code.len(), CODE_LENGTH);
            assert!(code.bytes().all(|c| CODE_ALPHABET.contains(&c)), "{code}");
        }
    }
}
