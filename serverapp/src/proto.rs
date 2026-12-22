//! Message helpers: error codes (§4.4), request IDs and field readers.

use serde_json::{json, Map, Value};

/// The error codes of §4.4; clients branch on these, never on `message`.
#[allow(clippy::enum_variant_names)] // `WrongCode` is the protocol's `wrong_code`.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Code {
    UnknownType,
    BadMessage,
    FeatureOff,
    VersionUnsupported,
    GameUnsupported,
    RateLimited,
    TooLarge,
    Busy,
    NotAllowed,
    BadSignature,
    Replaced,
    NotFound,
    LobbyFull,
    WrongCode,
    WrongState,
    StaleRevision,
    BadRules,
    BadInput,
}

impl Code {
    pub fn as_str(self) -> &'static str {
        match self {
            Code::UnknownType => "unknown_type",
            Code::BadMessage => "bad_message",
            Code::FeatureOff => "feature_off",
            Code::VersionUnsupported => "version_unsupported",
            Code::GameUnsupported => "game_unsupported",
            Code::RateLimited => "rate_limited",
            Code::TooLarge => "too_large",
            Code::Busy => "busy",
            Code::NotAllowed => "not_allowed",
            Code::BadSignature => "bad_signature",
            Code::Replaced => "replaced",
            Code::NotFound => "not_found",
            Code::LobbyFull => "lobby_full",
            Code::WrongCode => "wrong_code",
            Code::WrongState => "wrong_state",
            Code::StaleRevision => "stale_revision",
            Code::BadRules => "bad_rules",
            Code::BadInput => "bad_input",
        }
    }
}

/// A refused request: becomes `error{re, code, message, retry_after_s?}`.
#[derive(Debug)]
pub struct Fail {
    pub code: Code,
    pub message: &'static str,
    /// Only with `rate_limited` (§4.4).
    pub retry_after_s: Option<u64>,
}

impl Fail {
    pub fn new(code: Code, message: &'static str) -> Fail {
        Fail { code, message, retry_after_s: None }
    }

    pub fn rate_limited(message: &'static str, retry_after_s: u64) -> Fail {
        Fail { code: Code::RateLimited, message, retry_after_s: Some(retry_after_s.max(1)) }
    }

    pub fn to_json(&self, re: Option<u32>) -> Value {
        let mut v = error_message(re, self.code, self.message);
        if let Some(s) = self.retry_after_s {
            v["retry_after_s"] = json!(s);
        }
        v
    }
}

pub fn fail<T>(code: Code, message: &'static str) -> Result<T, Fail> {
    Err(Fail::new(code, message))
}

pub fn bad(message: &'static str) -> Fail {
    Fail::new(Code::BadMessage, message)
}

pub fn error_message(re: Option<u32>, code: Code, message: &str) -> Value {
    let mut v = json!({ "type": "error", "code": code.as_str(), "message": message });
    if let Some(re) = re {
        v["re"] = json!(re);
    }
    if code == Code::RateLimited {
        v["retry_after_s"] = json!(1);
    }
    v
}

/// Every message type a client may send (client.json).
pub const CLIENT_TYPES: [&str; 25] = [
    "hello",
    "identify",
    "leaderboard.get",
    "lobby.create",
    "lobby.join",
    "lobby.leave",
    "lobby.list",
    "lobby.spectate",
    "lobby.update",
    "match.desync",
    "match.peer_silent",
    "match.ready",
    "match.reject",
    "match.result",
    "match.start",
    "profile.get",
    "queue.join",
    "queue.leave",
    "relay.open",
    "seat.bot",
    "seat.clear",
    "seat.kick",
    "seat.update",
    "signal",
    "turn.request",
];

/// Typed readers over a JSON object that answer `bad_message` on a schema mismatch.
pub struct Fields<'a>(pub &'a Map<String, Value>);

impl<'a> Fields<'a> {
    pub fn get(&self, name: &str) -> Option<&'a Value> {
        self.0.get(name)
    }

    pub fn str(&self, name: &str, max_len: usize) -> Result<&'a str, Fail> {
        self.opt_str(name, max_len)?.ok_or_else(|| bad("missing string member"))
    }

    pub fn opt_str(&self, name: &str, max_len: usize) -> Result<Option<&'a str>, Fail> {
        match self.0.get(name) {
            None | Some(Value::Null) => Ok(None),
            Some(Value::String(s)) if s.chars().count() <= max_len => Ok(Some(s)),
            Some(_) => Err(bad("member is not a string of the allowed length")),
        }
    }

    pub fn uint(&self, name: &str, max: u64) -> Result<u64, Fail> {
        self.opt_uint(name, max)?.ok_or_else(|| bad("missing integer member"))
    }

    pub fn opt_uint(&self, name: &str, max: u64) -> Result<Option<u64>, Fail> {
        match self.0.get(name) {
            None | Some(Value::Null) => Ok(None),
            Some(v) => match v.as_u64() {
                Some(n) if n <= max => Ok(Some(n)),
                _ => Err(bad("member is not an integer in range")),
            },
        }
    }

    pub fn opt_bool(&self, name: &str) -> Result<Option<bool>, Fail> {
        match self.0.get(name) {
            None | Some(Value::Null) => Ok(None),
            Some(Value::Bool(b)) => Ok(Some(*b)),
            Some(_) => Err(bad("member is not a boolean")),
        }
    }

    pub fn uid(&self, name: &str) -> Result<&'a str, Fail> {
        let s = self.str(name, 22)?;
        if crate::ids::is_uid(s) {
            Ok(s)
        } else {
            Err(bad("member is not a 22-character base64url ID"))
        }
    }
}

/// A display name (§2): 1 to 16 Unicode scalar values, no control or format character (Cc, Cf).
pub fn valid_name(name: &str) -> bool {
    let n = name.chars().count();
    (1..=16).contains(&n) && !name.chars().any(|c| c.is_control() || is_format(c))
}

/// Unicode general category Cf (format characters), as listed in common.json's name pattern.
fn is_format(c: char) -> bool {
    matches!(c as u32,
        0x00ad | 0x0600..=0x0605 | 0x061c | 0x06dd | 0x070f | 0x0890..=0x0891 | 0x08e2 | 0x180e
        | 0x200b..=0x200f | 0x202a..=0x202e | 0x2060..=0x2064 | 0x2066..=0x206f | 0xfeff | 0xfff9..=0xfffb
        | 0x110bd | 0x110cd | 0x13430..=0x1343f | 0x1bca0..=0x1bca3 | 0x1d173..=0x1d17a | 0xe0001 | 0xe0020..=0xe007f)
}
