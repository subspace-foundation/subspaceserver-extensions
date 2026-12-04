//! `oss-ext-probe`: a client for the zone smoke test, built on oss-client's
//! session layer so the zone is seen exactly as an Open SubSpace client sees it.
//!
//! ```text
//! oss-ext-probe <mode> --server HOST:PORT --name NAME [--arena NAME] [--cache DIR] [--timeout SECS]
//!               [--listen SECS] [--wait-players N] [--expect TEXT]
//!               [--expect-position-rate N] [--settings-out FILE] [--at X,Y] [--from NAME]
//!               [--forbid NAMES]
//! ```
//!
//! Modes, each exiting 0 when its check holds and 1 otherwise:
//!
//! - `caps`: offer extensions, get a `CAPS_ACK`, download every listed pack
//!   (each must pass the client's archive checks), then play in the arena.
//!   With `--cache`, packs are kept there between runs; otherwise a fresh
//!   cache is used and removed.
//! - `classic`: never send `CAPS`, and play in the arena.
//! - `refused`: never send `CAPS`, ask for an arena that requires packs, and
//!   expect the zone's refusal.
//! - `malformed`: connect unencrypted, play, write malformed extension frames
//!   straight onto the connection, then check the zone still answers.
//! - `held`: connect unencrypted as a classic session, write a `CAPS` that
//!   lists no packs onto the connection (so the zone knows the client holds
//!   nothing, and the session asks for nothing), change to an arena that
//!   requires a pack, expect the zone to hold the entry, then write a
//!   `PACK_WANT` for `--pack-file`'s hash and expect to be sent into the arena
//!   once the pack has been sent. (oss-session lists the packs in its cache in
//!   its own `CAPS` and fetches the rest at once, so it can't be held itself.)
//! - `voice-listen`: as `caps`, then listen for `--listen` seconds in the
//!   arena and expect exactly one Voice Menu `PLAY`, for clip 1.
//! - `voice-send`: as `caps` but unencrypted; wait for `--wait-players` other
//!   players, then write `PLAY_REQ` clip 1 and two more requests at once
//!   (spam), and after the rate interval `PLAY_REQ` clip 4. Expect one
//!   `PLAY` (clip 1, own pid) and one `NACK` 1, nothing else.
//! - `voice-classic`: as `classic`, then stay `--listen` seconds and expect no
//!   extension data at all, and to still be connected.
//! - `greet`: as `classic`, and expect a chat message containing `--expect`
//!   (a server module's greeting).
//! - `rate-send`: as `caps`, take a warbird and sit at `--at`, sending a
//!   position each time one is due (the `position_rate` grant's rate); once
//!   `--wait-players` others are in, keep on for `--listen` seconds.
//! - `rate-watch`: as `rate-send`, and count the position updates heard from
//!   the player named `--from` while it stays `--listen` seconds; print
//!   `probe: heard N update(s) from NAME` and expect at least one.
//!
//! - `commands`: connect unencrypted as a classic session, write a `CAPS`
//!   offering `commands` (0x09) and a `CMD_LIST_REQ` onto the connection, and
//!   read the `CMD_LIST` from the raw stream (a datagram, or a sized
//!   transfer). Expect every name in `--expect` (comma-separated) and none in
//!   `--forbid`, then ask again with the revision held and expect `unchanged`.
//!   (oss-session has no command discovery yet, so the frames are read here.)
//!
//! In every mode, `--settings-out` writes the SHA-256 of the settings packet the
//! zone sent to FILE once playing, and `--expect-position-rate N` fails the run
//! unless `CAPS_ACK` granted `position_rate` with a delay of N ticks (0: not
//! granted, or no `CAPS_ACK` at all).
//!
//! Every line it prints starts with `probe:`.

use std::net::UdpSocket;
use std::time::{Duration, Instant};

use oss_proto::ext;
use oss_session::pack::PackCache;
use oss_session::security::{MechanismRegistry, SecurityMode, client_handshake, context};
use oss_session::{Session, SessionConfig, SessionEvent, State};

struct Options {
    mode: String,
    server: String,
    name: String,
    arena: Option<String>,
    cache: Option<std::path::PathBuf>,
    pack_file: Option<std::path::PathBuf>,
    timeout: Duration,
    listen: Duration,
    wait_players: usize,
    expect: Option<String>,
    expect_position_rate: Option<u8>,
    settings_out: Option<std::path::PathBuf>,
    at: (i16, i16),
    from: Option<String>,
    forbid: Option<String>,
}

const VOICE_PACK: &str = "example.voice-menu";

/// A `DATA` frame on `pack_idx`, written straight onto an unencrypted connection.
fn data_frame(pack_idx: u16, payload: &[u8]) -> Vec<u8> {
    let mut f = vec![0x40, 0x01, 0x10, 0x00];
    f.extend_from_slice(&pack_idx.to_le_bytes());
    f.extend_from_slice(&(payload.len() as u16).to_le_bytes());
    f.extend_from_slice(payload);
    f
}

fn parse() -> Result<Options, String> {
    let mut args = std::env::args().skip(1);
    let mode = args
        .next()
        .ok_or("mode needed: caps, classic, refused, malformed, held, voice-listen, voice-send, voice-classic, greet, rate-send, rate-watch or commands")?;
    let mut o = Options {
        mode,
        server: String::new(),
        name: "probe".into(),
        arena: None,
        cache: None,
        pack_file: None,
        timeout: Duration::from_secs(60),
        listen: Duration::from_secs(20),
        wait_players: 0,
        expect: None,
        expect_position_rate: None,
        settings_out: None,
        at: (8192, 8192),
        from: None,
        forbid: None,
    };
    while let Some(a) = args.next() {
        let mut value = || args.next().ok_or(format!("{a} needs a value"));
        match a.as_str() {
            "--server" => o.server = value()?,
            "--name" => o.name = value()?,
            "--arena" => o.arena = Some(value()?),
            "--cache" => o.cache = Some(value()?.into()),
            "--pack-file" => o.pack_file = Some(value()?.into()),
            "--timeout" => {
                o.timeout =
                    Duration::from_secs(value()?.parse().map_err(|e| format!("--timeout: {e}"))?)
            }
            "--listen" => {
                o.listen =
                    Duration::from_secs(value()?.parse().map_err(|e| format!("--listen: {e}"))?)
            }
            "--expect" => o.expect = Some(value()?),
            "--expect-position-rate" => {
                o.expect_position_rate = Some(
                    value()?
                        .parse()
                        .map_err(|e| format!("--expect-position-rate: {e}"))?,
                )
            }
            "--settings-out" => o.settings_out = Some(value()?.into()),
            "--at" => {
                let v = value()?;
                let parsed = v
                    .split_once(',')
                    .and_then(|(x, y)| Some((x.trim().parse().ok()?, y.trim().parse().ok()?)));
                o.at = parsed.ok_or(format!("--at: expected X,Y, got {v}"))?;
            }
            "--from" => o.from = Some(value()?),
            "--forbid" => o.forbid = Some(value()?),
            "--wait-players" => {
                o.wait_players = value()?
                    .parse()
                    .map_err(|e| format!("--wait-players: {e}"))?
            }
            _ => return Err(format!("unknown argument {a}")),
        }
    }
    if o.server.is_empty() {
        return Err("--server needed".into());
    }
    if o.mode == "held" && (o.pack_file.is_none() || o.arena.is_none()) {
        return Err("held needs --pack-file and --arena".into());
    }
    if o.mode == "rate-watch" && o.from.is_none() {
        return Err("rate-watch needs --from".into());
    }
    if o.mode == "commands" && o.expect.is_none() {
        return Err("commands needs --expect".into());
    }
    Ok(o)
}

/// The server's reliable packets, by sequence number, as read off an
/// unencrypted connection; and the extension frames found in them so far.
#[derive(Default)]
struct RawStream {
    reliable: std::collections::BTreeMap<u32, Vec<u8>>,
    next: u32,
    sized: Vec<u8>,
    frames: Vec<Vec<u8>>,
}

impl RawStream {
    /// Takes one datagram from the server.
    fn datagram(&mut self, d: &[u8]) {
        match d {
            [0x00, 0x03, a, b, c, e, rest @ ..] => {
                let seq = u32::from_le_bytes([*a, *b, *c, *e]);
                if seq >= self.next {
                    self.reliable.entry(seq).or_insert_with(|| rest.to_vec());
                }
                while let Some(p) = self.reliable.remove(&self.next) {
                    self.next += 1;
                    self.packet(&p);
                }
            }
            [0x00, 0x0e, rest @ ..] => {
                let mut r = rest;
                while let [len, tail @ ..] = r {
                    let n = (*len as usize).min(tail.len());
                    self.datagram(&tail[..n]);
                    r = &tail[n..];
                }
            }
            _ => self.packet(d),
        }
    }

    /// One packet, in order (unreliable, or reliable in sequence).
    fn packet(&mut self, p: &[u8]) {
        match p {
            [0x00, 0x0e, ..] | [0x00, 0x03, ..] => self.datagram(p),
            [0x00, 0x0a, a, b, c, e, chunk @ ..] => {
                let total = u32::from_le_bytes([*a, *b, *c, *e]) as usize;
                self.sized.extend_from_slice(chunk);
                if self.sized.len() >= total {
                    let whole = std::mem::take(&mut self.sized);
                    if whole.first() == Some(&0x40) {
                        self.frames.push(whole);
                    }
                }
            }
            [0x40, ..] => self.frames.push(p.to_vec()),
            _ => {}
        }
    }
}

/// A control frame written straight onto an unencrypted connection.
fn control_frame(msg: u8, body: &[u8]) -> Vec<u8> {
    let mut f = vec![0x40, 0x01, msg, 0x00, 0xff, 0xff];
    f.extend_from_slice(&(body.len() as u16).to_le_bytes());
    f.extend_from_slice(body);
    f
}

/// A `CMD_LIST` frame's revision, `unchanged` flag and command names.
fn cmd_list(frame: &[u8]) -> Option<(u32, bool, Vec<String>)> {
    if frame.len() < 4 || frame[0] != 0x40 || frame[1] != 0x01 || frame[2] != 0x15 {
        return None;
    }
    let long = frame[3] & 0x01 != 0;
    let body = if long {
        frame.get(10..)?
    } else {
        frame.get(8..)?
    };
    let revision = u32::from_le_bytes(body.get(0..4)?.try_into().ok()?);
    let unchanged = body.get(4)? & 0x01 != 0;
    let count = u16::from_le_bytes(body.get(5..7)?.try_into().ok()?) as usize;
    let mut r = body.get(7..)?;
    let mut names = Vec::new();
    for _ in 0..count {
        let n = *r.first()? as usize;
        names.push(String::from_utf8(r.get(1..1 + n)?.to_vec()).ok()?);
        r = r.get(1 + n + 1..)?; // name, targets
        for _ in 0..3 {
            let n = *r.first()? as usize; // category, args, summary
            r = r.get(1 + n..)?;
        }
        let n = u16::from_le_bytes(r.get(0..2)?.try_into().ok()?) as usize; // help
        r = r.get(2 + n..)?;
    }
    Some((revision, unchanged, names))
}

/// Malformed extension frames, as a misbehaving client might send them.
fn malformed_frames() -> Vec<Vec<u8>> {
    let mut frames: Vec<Vec<u8>> = vec![
        vec![0x40],                                              // truncated header
        vec![0x40, 0x09, 0x01, 0x00],                            // unknown proto
        vec![0x40, 0x01, 0x7f, 0x00, 0xff, 0xff, 0x00, 0x00],    // unknown msg
        vec![0x40, 0x01, 0x10, 0x00, 0xff, 0xff, 0x01, 0x00, 1], // DATA on the control index
        vec![0x40, 0x01, 0x03, 0x00, 0xff, 0xff, 0x20, 0x00],    // PACK_WANT, body missing
        vec![
            0x40, 0x01, 0x01, 0x00, 0xff, 0xff, 0x05, 0x00, 1, 1, 200, 1, 1,
        ], // CAPS, count past the end
        vec![0x40, 0x01, 0x01, 0x01, 0xff, 0xff, 0x00, 0x00],    // long flag in a datagram
        vec![0x40, 0x01, 0x10, 0x00, 0x07, 0x00, 0x00, 0x00],    // DATA on an unassigned index
        vec![0x40, 0x01, 0x02, 0x00, 0xff, 0xff, 0x03, 0x00, 1, 0, 0], // CAPS_ACK sent the wrong way
    ];
    // One over the 480-byte frame limit.
    let mut big = vec![0x40, 0x01, 0x10, 0x00, 0x00, 0x00];
    big.extend_from_slice(&((481 - 8) as u16).to_le_bytes());
    big.resize(481, 0xaa);
    frames.push(big);
    frames
}

fn main() {
    let o = match parse() {
        Ok(o) => o,
        Err(e) => {
            eprintln!("probe: error: {e}");
            std::process::exit(2);
        }
    };
    let ok = run(&o);
    println!("probe: {} {}", o.mode, if ok { "PASSED" } else { "FAILED" });
    std::process::exit(if ok { 0 } else { 1 });
}

fn run(o: &Options) -> bool {
    let caps = matches!(
        o.mode.as_str(),
        "caps" | "voice-listen" | "voice-send" | "rate-send" | "rate-watch"
    );
    let unencrypted = matches!(
        o.mode.as_str(),
        "malformed" | "held" | "voice-send" | "commands"
    );
    let raw_cmds = o.mode == "commands";
    let temp_cache = o.cache.is_none();
    let cache_dir = o.cache.clone().unwrap_or_else(|| {
        std::env::temp_dir().join(format!("oss-ext-probe-{}-{}", o.name, std::process::id()))
    });
    if temp_cache {
        let _ = std::fs::remove_dir_all(&cache_dir);
    }

    let socket = UdpSocket::bind("127.0.0.1:0").and_then(|s| {
        s.connect(&o.server)?;
        s.set_nonblocking(true)?;
        Ok(s)
    });
    let socket = match socket {
        Ok(s) => s,
        Err(e) => {
            println!("probe: socket: {e}");
            return false;
        }
    };
    let server_ip = match socket.peer_addr() {
        Ok(std::net::SocketAddr::V4(v4)) => u32::from(*v4.ip()),
        _ => 0,
    };
    let bound_port = socket.local_addr().map(|a| a.port()).unwrap_or(0);

    // The hash `held` asks for, from the zone's own pack archive.
    let want_sha = match o.pack_file.as_ref().map(std::fs::read) {
        Some(Ok(bytes)) => Some(oss_session::pack::sha256(&bytes)),
        Some(Err(e)) => {
            println!("probe: --pack-file: {e}");
            return false;
        }
        None => None,
    };
    // `held` and `commands` write their own CAPS onto a classic session.
    let raw_caps = o.mode == "held" || raw_cmds;

    let cfg = SessionConfig {
        name: o.name.clone(),
        password: "probe".into(),
        // `held` logs in to the public arena and changes to `--arena` after its CAPS.
        arena: if raw_caps { None } else { o.arena.clone() },
        new_user: true,
        extensions: if (caps || unencrypted) && !raw_caps {
            SessionConfig::default().extensions
        } else {
            None
        },
        ..Default::default()
    };
    let registry = MechanismRegistry::builtin();
    let mode = if unencrypted {
        // The VIE handshake with key 0: SubspaceServer answers key 0 and neither
        // side encrypts, so raw frames can be written onto the connection.
        match SecurityMode::parse("none", &registry) {
            Ok(m) => m,
            Err(e) => {
                println!("probe: security: {e}");
                return false;
            }
        }
    } else {
        SecurityMode::Auto
    };
    let negotiation = match client_handshake(&registry, &mode, &context(0x5eed, None, None)) {
        Ok(n) => n,
        Err(e) => {
            println!("probe: security: {e}");
            return false;
        }
    };
    let start = Instant::now();
    let now = || start.elapsed().as_millis() as u64;
    let mut session = Session::with_negotiation(cfg, now(), negotiation);
    if caps {
        session.set_pack_cache(Some(PackCache::new(&cache_dir)));
    }

    let mut buf = vec![0u8; 2048];
    let mut listed: Option<usize> = None;
    let mut position_rate: Option<u8> = None;
    let mut ready = 0usize;
    let mut refused_msg = false;
    let mut playing_at: Option<Instant> = None;
    let mut junk_sent = false;
    let mut asked_arena = false;
    let mut held_msg = false;
    let mut caps_sent_at: Option<Instant> = None;
    let mut go_sent = false;
    let mut want_sent = false;
    let mut arena_asked_at: Option<Instant> = None;
    let mut in_arena: Option<String> = None;
    let mut asked_after_junk = false;
    let mut ok = false;
    let mut voice_idx: Option<u16> = None;
    let mut plays: Vec<(u8, u16)> = Vec::new();
    let mut nacks: Vec<u8> = Vec::new();
    let mut other_data = 0usize;
    let mut voice_sent_at: Option<Instant> = None;
    let mut clip4_sent = false;
    let mut others_since: Option<Instant> = None;
    let mut expected_seen = false;
    let mut in_ship = false;
    let mut heard = 0usize;
    let mut raw = RawStream::default();
    let mut lists: Vec<(u32, bool, Vec<String>)> = Vec::new();
    let mut req_sent = 0usize;

    while start.elapsed() < o.timeout && session.state() != State::Closed {
        session.set_local_endpoint(server_ip, bound_port);
        loop {
            match socket.recv(&mut buf) {
                Ok(n) => {
                    if raw_cmds {
                        raw.datagram(&buf[..n]);
                    }
                    session.handle_datagram(now(), &buf[..n])
                }
                Err(e) if e.kind() == std::io::ErrorKind::WouldBlock => break,
                Err(e) if e.kind() == std::io::ErrorKind::ConnectionRefused => break,
                Err(e) => {
                    println!("probe: socket: {e}");
                    return false;
                }
            }
        }
        session.tick(now());

        while let Some(ev) = session.poll_event() {
            match ev {
                SessionEvent::Connected => {
                    println!(
                        "probe: connected ({})",
                        session.cipher_name().unwrap_or("?")
                    )
                }
                SessionEvent::LoggedIn => println!("probe: logged in"),
                SessionEvent::LoginFailed { message, .. } => {
                    println!("probe: login failed: {message}");
                    return false;
                }
                SessionEvent::RegistrationWanted => {
                    session.skip_registration();
                }
                SessionEvent::ExtGranted { grant, packs } => {
                    position_rate = grant.caps.position_rate;
                    println!(
                        "probe: position_rate granted: {}",
                        position_rate.map_or("no".into(), |d| format!("{d} ticks"))
                    );
                    println!(
                        "probe: extensions granted: protocol {}, {} pack(s): {}",
                        grant.ext_protocol,
                        packs.len(),
                        packs
                            .iter()
                            .map(|p| format!(
                                "{} {}.{}.{} [{}] idx {}",
                                p.pack.id,
                                p.pack.version[0],
                                p.pack.version[1],
                                p.pack.version[2],
                                if p.required { "required" } else { "optional" },
                                p.pack_idx
                            ))
                            .collect::<Vec<_>>()
                            .join(", ")
                    );
                    if !caps && !unencrypted {
                        println!("probe: CAPS_ACK although this client is classic");
                        return false;
                    }
                    listed = Some(packs.len());
                    voice_idx = packs
                        .iter()
                        .find(|p| p.pack.id == VOICE_PACK)
                        .map(|p| p.pack_idx);
                }
                SessionEvent::PackReady {
                    listing, cached, ..
                } => {
                    println!(
                        "probe: pack ready: {} (from cache: {cached})",
                        listing.pack.id
                    );
                    ready += 1;
                }
                SessionEvent::PackFailed { listing, reason } => {
                    println!("probe: pack failed: {}: {reason}", listing.pack.id);
                    return false;
                }
                SessionEvent::MapNeeded { name, .. } => {
                    println!("probe: downloading map {name}");
                    session.download_map();
                }
                SessionEvent::Chat { text, .. } => {
                    println!("probe: chat: {text}");
                    if text.contains("requires add-on packs") {
                        refused_msg = true;
                    }
                    if text.contains("Downloading the add-on packs") {
                        held_msg = true;
                    }
                    if o.expect.as_deref().is_some_and(|e| text.contains(e)) {
                        expected_seen = true;
                    }
                }
                SessionEvent::ArenaList(list) => {
                    in_arena = list.iter().find(|a| a.yours).map(|a| a.name.clone());
                    println!(
                        "probe: arena list: {} arena(s), in {}",
                        list.len(),
                        in_arena.as_deref().unwrap_or("?")
                    );
                    if junk_sent {
                        ok = true;
                    }
                }
                SessionEvent::Playing => {
                    println!("probe: playing ({} player(s))", session.players().count());
                    if let Some(path) = &o.settings_out {
                        let Some(settings) = session.settings() else {
                            println!("probe: playing without a settings packet");
                            return false;
                        };
                        let hex: String = oss_session::pack::sha256(&settings.to_bytes())
                            .iter()
                            .map(|b| format!("{b:02x}"))
                            .collect();
                        println!("probe: settings sha256 {hex}");
                        if let Err(e) = std::fs::write(path, &hex) {
                            println!("probe: --settings-out: {e}");
                            return false;
                        }
                    }

                    playing_at = Some(Instant::now());
                    asked_arena = false;
                    in_arena = None;
                }
                SessionEvent::ExtData { pack_idx, payload } => {
                    match (Some(pack_idx) == voice_idx, payload.as_slice()) {
                        (true, [0x02, clip, lo, hi, ..]) => {
                            let pid = u16::from_le_bytes([*lo, *hi]);
                            println!("probe: voice PLAY clip {clip} from pid {pid}");
                            plays.push((*clip, pid));
                        }
                        (true, [0x03, reason, ..]) => {
                            println!("probe: voice NACK {reason}");
                            nacks.push(*reason);
                        }
                        _ => {
                            println!("probe: DATA on pack_idx {pack_idx}: {payload:02x?}");
                            other_data += 1;
                        }
                    }
                }
                SessionEvent::PlayerMoved(pid) => {
                    if o.from.as_deref().is_some_and(|from| {
                        session
                            .player(pid)
                            .is_some_and(|p| p.name.eq_ignore_ascii_case(from))
                    }) {
                        heard += 1;
                    }
                }
                SessionEvent::Closed(reason) => {
                    println!("probe: disconnected: {reason:?}");
                }
                _ => {}
            }
        }

        // Each mode's check.
        match o.mode.as_str() {
            "caps" => {
                if playing_at.is_some() && listed.is_some_and(|n| ready == n) {
                    match (&o.arena, &in_arena) {
                        // Ask the zone which arena this is (?arena marks your own).
                        (Some(_), None) if !asked_arena => {
                            session.send_chat(oss_session::chat_type::PUBLIC, 0, "?arena");
                            asked_arena = true;
                        }
                        (Some(want), Some(got)) if got.eq_ignore_ascii_case(want) => ok = true,
                        (None, _) => ok = true,
                        // Elsewhere for now: a held entry moves the player when the packs are sent.
                        _ => {}
                    }
                }
            }
            "held" => {
                if playing_at.is_some() && caps_sent_at.is_none() {
                    let offer = ext::Caps {
                        ext_protocol: ext::PROTO,
                        api_version: 1,
                        caps: ext::Capabilities::default(),
                        packs: Vec::new(),
                    };
                    match ext::Frame::control(ext::Message::Caps(offer)).encode(ext::Via::DATAGRAM)
                    {
                        Ok(f) => {
                            let _ = socket.send(&f);
                            println!("probe: sent CAPS listing no packs");
                        }
                        Err(e) => {
                            println!("probe: CAPS: {e}");
                            return false;
                        }
                    }
                    caps_sent_at = Some(Instant::now());
                }
                if !go_sent
                    && caps_sent_at.is_some_and(|t| t.elapsed() > Duration::from_secs(1))
                    && let Some(arena) = &o.arena
                {
                    // As Continuum's ?go does: the client asks to enter the arena.
                    session.change_arena(arena);
                    println!("probe: asked to enter {arena}");
                    go_sent = true;
                }
                if held_msg
                    && !want_sent
                    && let Some(sha) = want_sha
                {
                    let mut f = vec![0x40, 0x01, 0x03, 0x00, 0xff, 0xff, 0x20, 0x00];
                    f.extend_from_slice(&sha);
                    let _ = socket.send(&f);
                    println!("probe: entry held; sent PACK_WANT");
                    want_sent = true;
                }
                if want_sent {
                    // Ask which arena this is (?arena marks your own) until the
                    // zone has moved the player into the one it asked for.
                    match (&o.arena, &in_arena) {
                        (Some(want), Some(got)) if got.eq_ignore_ascii_case(want) => ok = true,
                        _ if arena_asked_at
                            .is_none_or(|t| t.elapsed() > Duration::from_secs(1)) =>
                        {
                            session.send_chat(oss_session::chat_type::PUBLIC, 0, "?arena");
                            arena_asked_at = Some(Instant::now());
                        }
                        _ => {}
                    }
                }
            }
            "commands" => {
                if playing_at.is_some() && caps_sent_at.is_none() {
                    // CAPS offering only `commands`: ep 1, api 1, one cap (0x09, no value), no packs.
                    let _ = socket.send(&control_frame(0x01, &[1, 1, 1, 0x09, 0, 0]));
                    println!("probe: sent CAPS offering commands");
                    caps_sent_at = Some(Instant::now());
                }
                for f in raw.frames.drain(..) {
                    if let Some(list) = cmd_list(&f) {
                        println!(
                            "probe: CMD_LIST revision {}, unchanged {}, {} command(s): {}",
                            list.0,
                            list.1,
                            list.2.len(),
                            list.2.join(" ")
                        );
                        lists.push(list);
                    }
                }
                let held_rev = lists.first().map_or(0, |l| l.0);
                if req_sent < 2
                    && req_sent == lists.len()
                    && caps_sent_at.is_some_and(|t| t.elapsed() > Duration::from_secs(1))
                {
                    let _ = socket.send(&control_frame(0x14, &held_rev.to_le_bytes()));
                    println!("probe: sent CMD_LIST_REQ {held_rev}");
                    req_sent += 1;
                }
                if lists.len() == 2 {
                    let names = &lists[0].2;
                    let list = |s: &Option<String>| -> Vec<String> {
                        s.iter()
                            .flat_map(|s| s.split(','))
                            .map(|n| n.trim().to_string())
                            .filter(|n| !n.is_empty())
                            .collect()
                    };
                    let missing: Vec<String> = list(&o.expect)
                        .into_iter()
                        .filter(|n| !names.contains(n))
                        .collect();
                    let forbidden: Vec<String> = list(&o.forbid)
                        .into_iter()
                        .filter(|n| names.contains(n))
                        .collect();
                    let again = &lists[1];
                    let unchanged = again.1 && again.0 == lists[0].0 && again.2.is_empty();
                    println!(
                        "probe: missing {missing:?}, forbidden but listed {forbidden:?}, second answer unchanged {unchanged}"
                    );
                    ok = !lists[0].1
                        && lists[0].0 != 0
                        && missing.is_empty()
                        && forbidden.is_empty()
                        && unchanged;
                    if !ok {
                        break;
                    }
                }
            }
            "classic" => {
                if playing_at.is_some() {
                    ok = true;
                }
            }
            "voice-listen" | "voice-classic" => {
                let ready_to_listen = if o.mode == "voice-classic" {
                    playing_at.is_some()
                } else {
                    playing_at.is_some() && listed.is_some_and(|n| ready == n)
                };
                if ready_to_listen && voice_sent_at.is_none() {
                    println!("probe: listening for {}s", o.listen.as_secs());
                    voice_sent_at = Some(Instant::now()); // listening since
                }
                if voice_sent_at.is_some_and(|t| t.elapsed() >= o.listen) {
                    let want: &[u8] = if o.mode == "voice-classic" { &[] } else { &[1] };
                    let clips: Vec<u8> = plays.iter().map(|p| p.0).collect();
                    let connected = session.state() != State::Closed;
                    ok = clips == want && nacks.is_empty() && other_data == 0 && connected;
                    println!(
                        "probe: heard plays {clips:?}, nacks {nacks:?}, other DATA {other_data}, connected {connected}"
                    );
                    if !ok {
                        break;
                    }
                }
            }
            "voice-send" => {
                let others = session
                    .players()
                    .filter(|p| Some(p.pid) != session.pid())
                    .count();
                let ready_here = playing_at.is_some()
                    && listed.is_some_and(|n| ready == n)
                    && others >= o.wait_players;
                if !ready_here {
                    others_since = None;
                } else if others_since.is_none() {
                    others_since = Some(Instant::now());
                }
                // Give the others a moment to finish downloading the pack.
                if voice_sent_at.is_none()
                    && others_since.is_some_and(|t| t.elapsed() > Duration::from_secs(2))
                {
                    let Some(idx) = voice_idx else {
                        println!("probe: {VOICE_PACK} not offered");
                        return false;
                    };
                    // Clip 1, then two more at once: the rate limit drops those silently.
                    for clip in [1u8, 2, 3] {
                        let _ = socket.send(&data_frame(idx, &[0x01, clip]));
                    }
                    println!(
                        "probe: {others} other player(s); sent PLAY_REQ 1, then 2 and 3 at once"
                    );
                    voice_sent_at = Some(Instant::now());
                }
                if let (Some(at), Some(idx)) = (voice_sent_at, voice_idx) {
                    if !clip4_sent && at.elapsed() > Duration::from_millis(2300) {
                        let _ = socket.send(&data_frame(idx, &[0x01, 4]));
                        println!("probe: sent PLAY_REQ 4");
                        clip4_sent = true;
                    }
                    if at.elapsed() > Duration::from_millis(4000) {
                        let me = session.pid().map(|p| p as u16);
                        ok = plays.len() == 1
                            && plays[0].0 == 1
                            && Some(plays[0].1) == me
                            && nacks == [1]
                            && other_data == 0;
                        println!(
                            "probe: plays {plays:?} (own pid {me:?}), nacks {nacks:?}, other DATA {other_data}"
                        );
                        if !ok {
                            break;
                        }
                    }
                }
            }
            "rate-send" | "rate-watch" => {
                let ready_here = playing_at.is_some() && listed.is_some_and(|n| ready == n);
                if ready_here && !in_ship {
                    session.set_ship(0);
                    in_ship = true;
                    println!("probe: warbird at {:?}", o.at);
                }
                if in_ship && session.position_due(now()) {
                    let pos = oss_session::OwnPosition {
                        x: o.at.0,
                        y: o.at.1,
                        energy: 1000,
                        ..Default::default()
                    };
                    session.send_position(now(), &pos);
                }
                let others = session
                    .players()
                    .filter(|p| Some(p.pid) != session.pid())
                    .count();
                if in_ship && others >= o.wait_players && others_since.is_none() {
                    println!(
                        "probe: {others} other player(s); staying {}s",
                        o.listen.as_secs()
                    );
                    others_since = Some(Instant::now());
                }
                if others_since.is_some_and(|t| t.elapsed() >= o.listen) {
                    if let Some(from) = &o.from {
                        println!("probe: heard {heard} update(s) from {from}");
                        ok = heard > 0;
                        if !ok {
                            break;
                        }
                    } else {
                        ok = true;
                    }
                }
            }
            "greet" => {
                if playing_at.is_some() && expected_seen {
                    ok = true;
                }
            }
            "refused" => {
                if refused_msg {
                    ok = true;
                }
            }
            "malformed" => {
                if let Some(at) = playing_at {
                    if !junk_sent {
                        for f in malformed_frames() {
                            let _ = socket.send(&f);
                        }
                        println!("probe: sent {} malformed frames", malformed_frames().len());
                        junk_sent = true;
                    } else if !asked_after_junk && at.elapsed() > Duration::from_millis(500) {
                        // ?arena makes the zone answer with its arena list.
                        session.send_chat(oss_session::chat_type::PUBLIC, 0, "?arena");
                        asked_after_junk = true;
                    }
                }
            }
            _ => {
                println!("probe: unknown mode {}", o.mode);
                return false;
            }
        }
        if ok {
            break;
        }

        while let Some(d) = session.poll_transmit() {
            let _ = socket.send(&d);
        }
        std::thread::sleep(Duration::from_millis(5));
    }

    session.disconnect();
    while let Some(d) = session.poll_transmit() {
        let _ = socket.send(&d);
    }
    if temp_cache {
        let _ = std::fs::remove_dir_all(&cache_dir);
    }
    if let Some(want) = o.expect_position_rate {
        let got = position_rate.unwrap_or(0);
        if got != want {
            println!("probe: position_rate {got}, expected {want}");
            return false;
        }
    }
    if !ok {
        println!(
            "probe: state {:?}, listed {listed:?}, ready {ready}, refused message {refused_msg}",
            session.state()
        );
    }
    ok
}
