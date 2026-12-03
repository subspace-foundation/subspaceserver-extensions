//! `oss-ext-probe`: a client for the zone smoke test, built on oss-client's
//! session layer so the zone is seen exactly as an Open SubSpace client sees it.
//!
//! ```text
//! oss-ext-probe <mode> --server HOST:PORT --name NAME [--arena NAME] [--cache DIR] [--timeout SECS]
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
//! - `held`: connect unencrypted with the pack already in `--cache` (so the
//!   session asks for nothing), ask for an arena that requires it, expect the
//!   zone to hold the entry, then write a `PACK_WANT` onto the connection and
//!   expect to be sent into the arena once the pack has been sent.
//!
//! Every line it prints starts with `probe:`.

use std::net::UdpSocket;
use std::time::{Duration, Instant};

use oss_session::pack::PackCache;
use oss_session::security::{MechanismRegistry, SecurityMode, client_handshake, context};
use oss_session::{Session, SessionConfig, SessionEvent, State};

struct Options {
    mode: String,
    server: String,
    name: String,
    arena: Option<String>,
    cache: Option<std::path::PathBuf>,
    timeout: Duration,
}

fn parse() -> Result<Options, String> {
    let mut args = std::env::args().skip(1);
    let mode = args.next().ok_or("mode needed: caps, classic, refused or malformed")?;
    let mut o = Options {
        mode,
        server: String::new(),
        name: "probe".into(),
        arena: None,
        cache: None,
        timeout: Duration::from_secs(60),
    };
    while let Some(a) = args.next() {
        let mut value = || args.next().ok_or(format!("{a} needs a value"));
        match a.as_str() {
            "--server" => o.server = value()?,
            "--name" => o.name = value()?,
            "--arena" => o.arena = Some(value()?),
            "--cache" => o.cache = Some(value()?.into()),
            "--timeout" => {
                o.timeout = Duration::from_secs(value()?.parse().map_err(|e| format!("--timeout: {e}"))?)
            }
            _ => return Err(format!("unknown argument {a}")),
        }
    }
    if o.server.is_empty() {
        return Err("--server needed".into());
    }
    Ok(o)
}

/// Malformed extension frames, as a misbehaving client might send them.
fn malformed_frames() -> Vec<Vec<u8>> {
    let mut frames: Vec<Vec<u8>> = vec![
        vec![0x40],                                              // truncated header
        vec![0x40, 0x09, 0x01, 0x00],                            // unknown proto
        vec![0x40, 0x01, 0x7f, 0x00, 0xff, 0xff, 0x00, 0x00],    // unknown msg
        vec![0x40, 0x01, 0x10, 0x00, 0xff, 0xff, 0x01, 0x00, 1], // DATA on the control index
        vec![0x40, 0x01, 0x03, 0x00, 0xff, 0xff, 0x20, 0x00],    // PACK_WANT, body missing
        vec![0x40, 0x01, 0x01, 0x00, 0xff, 0xff, 0x05, 0x00, 1, 1, 200, 1, 1], // CAPS, count past the end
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
    let caps = o.mode == "caps" || o.mode == "held";
    let unencrypted = o.mode == "malformed" || o.mode == "held";
    let temp_cache = o.cache.is_none();
    let cache_dir = o
        .cache
        .clone()
        .unwrap_or_else(|| std::env::temp_dir().join(format!("oss-ext-probe-{}-{}", o.name, std::process::id())));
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

    let cfg = SessionConfig {
        name: o.name.clone(),
        password: "probe".into(),
        arena: o.arena.clone(),
        new_user: true,
        extensions: if caps || unencrypted {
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
    let mut ready = 0usize;
    let mut refused_msg = false;
    let mut playing_at: Option<Instant> = None;
    let mut junk_sent = false;
    let mut asked_arena = false;
    let mut required: Vec<[u8; 32]> = Vec::new();
    let mut held_msg = false;
    let mut want_sent = false;
    let mut in_arena: Option<String> = None;
    let mut asked_after_junk = false;
    let mut ok = false;

    while start.elapsed() < o.timeout && session.state() != State::Closed {
        session.set_local_endpoint(server_ip, bound_port);
        loop {
            match socket.recv(&mut buf) {
                Ok(n) => session.handle_datagram(now(), &buf[..n]),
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
                    println!("probe: connected ({})", session.cipher_name().unwrap_or("?"))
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
                    required = packs.iter().filter(|p| p.required || o.mode == "held").map(|p| p.pack.sha256).collect();
                }
                SessionEvent::PackReady { listing, cached, .. } => {
                    println!("probe: pack ready: {} (from cache: {cached})", listing.pack.id);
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
                    playing_at = Some(Instant::now());
                    asked_arena = false;
                    in_arena = None;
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
                if held_msg && !want_sent && playing_at.is_some() {
                    for sha in &required {
                        let mut f = vec![0x40, 0x01, 0x03, 0x00, 0xff, 0xff, 0x20, 0x00];
                        f.extend_from_slice(sha);
                        let _ = socket.send(&f);
                    }
                    println!("probe: entry held; sent PACK_WANT for {} pack(s)", required.len());
                    want_sent = true;
                }
                if want_sent && playing_at.is_some() {
                    match (&o.arena, &in_arena) {
                        (Some(_), None) if !asked_arena => {
                            session.send_chat(oss_session::chat_type::PUBLIC, 0, "?arena");
                            asked_arena = true;
                        }
                        (Some(want), Some(got)) if got.eq_ignore_ascii_case(want) => ok = true,
                        _ => {}
                    }
                }
            }
            "classic" => {
                if playing_at.is_some() {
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
    if !ok {
        println!(
            "probe: state {:?}, listed {listed:?}, ready {ready}, refused message {refused_msg}",
            session.state()
        );
    }
    ok
}
