use inksense_core::protocol::{Error, Frame, Kind, MAX_PAYLOAD};
use std::fmt::Write;

fn hex(bytes: &[u8]) -> String {
    let mut result = String::with_capacity(bytes.len() * 2);
    for byte in bytes {
        write!(result, "{byte:02x}").unwrap();
    }
    result
}

// Compare the decoded payload to the generator's independent scalar summary.
fn summary(frame: &Frame<'_>) -> String {
    let p = frame.payload;
    let word = |i: usize| u16::from_le_bytes(p[i..i + 2].try_into().unwrap());
    let dword = |i: usize| u32::from_le_bytes(p[i..i + 4].try_into().unwrap());
    let qword = |i: usize| u64::from_le_bytes(p[i..i + 8].try_into().unwrap());
    match frame.kind {
        Kind::Hello => format!(
            "w={};h={};hz={};caps={};token={};nameHex={}",
            word(0), word(2), word(4), dword(6), qword(10), hex(&p[19..])
        ),
        Kind::HelloAck => format!(
            concat!(
                "status={};codec={};displayMode={};assignedSession={};",
                "streamW={};streamH={};fps={};videoPort={};hostCaps={};watchdogMs={}"
            ),
            p[0], p[1], p[2], dword(4), word(8), word(10), word(12), word(14), dword(16), dword(20)
        ),
        Kind::Ack => format!("ackedSeq={};status={}", dword(0), dword(4)),
        Kind::Ping | Kind::Pong => format!("clientTs={}", qword(0)),
        Kind::Bye => format!("reason={}", p[0]),
        Kind::PenBatch => format!("count={};action={};flags={};batchId={}", word(0), p[2], p[3], dword(4)),
        Kind::TouchFrame => format!("count={};touchFlags={}", p[0], p[1]),
        Kind::KeyEvent => format!(
            "cmdId={};action={};mods={};param={}",
            word(0), p[2], p[3], i32::from_le_bytes(p[4..8].try_into().unwrap())
        ),
        Kind::ProfileSync => {
            let end = 3 + p[2] as usize;
            format!("profileId={};touchPolicy={};nameHex={};slotCount={}", p[0], p[1], hex(&p[3..end]), p[end])
        }
        Kind::DisplayReq => format!("reqType={};value={}", p[0], p[1]),
        Kind::DisplayState => format!(
            "displayMode={};orientation={};codec={};stateFlags={};streamW={};streamH={};fps={};dpi={}",
            p[0], p[1], p[2], p[3], word(4), word(6), word(8), word(10)
        ),
        Kind::VideoChunk => format!(
            "frameId={};chunk={}/{};codec={};flags={};w={};h={};dataLen={}",
            dword(0), word(4), word(6), p[8], p[9], word(10), word(12), p.len() - 20
        ),
        Kind::VideoFeedback => format!("type={};lastFrame={};decodeUs={}", p[0], dword(4), dword(8)),
    }
}

#[test]
fn goldens() {
    let mut counts = [0, 0];
    for line in include_str!("../../protocol/vectors/vectors.txt").lines() {
        let fields: Vec<_> = line.split('|').collect();
        let case = fields[1];
        let hex = fields[2];
        let data: Vec<u8> = (0..hex.len())
            .step_by(2)
            .map(|i| u8::from_str_radix(&hex[i..i + 2], 16).unwrap())
            .collect();
        match fields[0] {
            "OK" => {
                let f = Frame::decode(&data).unwrap_or_else(|e| panic!("{case}: {e:?}"));
                assert_eq!(f.kind as u8, fields[3].parse::<u8>().unwrap(), "{case}");
                assert_eq!(summary(&f), fields[4], "{case}");
                assert_eq!(
                    format!(
                        "session={};seq={};ts={};flags={}",
                        f.session, f.seq, f.timestamp_us, f.flags
                    ),
                    fields[5],
                    "{case}"
                );
                assert_eq!(f.encode().unwrap(), data, "{case}");
                counts[0] += 1;
            }
            "BAD" => {
                assert!(Frame::decode(&data).is_err(), "{case}");
                counts[1] += 1;
            }
            _ => panic!("unexpected vector {case}"),
        }
    }
    assert_eq!(counts, [27, 21]);
}

#[test]
fn malformed_payloads_fail_before_encoding() {
    let mut hello = [0; 20];
    hello[18] = 1;
    hello[19] = 0xff;
    let frame = Frame {
        kind: Kind::Hello,
        flags: 0,
        session: 0,
        seq: 1,
        timestamp_us: 0,
        payload: &hello,
    };
    assert_eq!(frame.encode(), Err(Error::Payload));
    let p = [1, 0, 1, b'P', 1, 100, 0, 0, 2, b'A', b'B'];
    for len in 0..p.len() {
        assert_eq!(
            Frame {
                kind: Kind::ProfileSync,
                payload: &p[..len],
                ..frame
            }
            .encode(),
            Err(Error::Payload)
        );
    }
    let mut video = vec![1; MAX_PAYLOAD];
    video[4..6].fill(0);
    video[18..20].fill(0);
    let v = Frame {
        kind: Kind::VideoChunk,
        payload: &video,
        ..frame
    };
    assert_eq!(Frame::decode(&v.encode().unwrap()).unwrap(), v);
    video.push(1);
    assert_eq!(
        Frame {
            kind: Kind::VideoChunk,
            payload: &video,
            ..frame
        }
        .encode(),
        Err(Error::Size)
    );
}
