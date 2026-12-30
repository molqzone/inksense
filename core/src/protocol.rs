//! Validated ISKP v1 frames. Both encoding and decoding use the same checks.
//! The decoder borrows the input, including video data, without allocations.

pub const MAX_PAYLOAD: usize = 65_536;
const HEADER: usize = 28;
const OVERHEAD: usize = HEADER + 4;

#[derive(Debug, PartialEq, Eq, Clone, Copy)]
#[repr(i32)]
pub enum Error {
    Size = 1,
    Magic = 2,
    Version = 3,
    Length = 4,
    Crc = 5,
    UnknownType = 6,
    Payload = 7,
    Reserved = 8,
}

#[derive(Debug, PartialEq, Eq, Clone, Copy)]
#[repr(u8)]
pub enum Kind {
    Hello = 1,
    HelloAck = 2,
    Ack = 3,
    Ping = 4,
    Pong = 5,
    Bye = 6,
    PenBatch = 10,
    TouchFrame = 11,
    KeyEvent = 12,
    ProfileSync = 13,
    DisplayReq = 14,
    DisplayState = 15,
    VideoChunk = 20,
    VideoFeedback = 21,
}

impl TryFrom<u8> for Kind {
    type Error = Error;

    fn try_from(value: u8) -> Result<Self, Error> {
        use Kind::*;
        Ok(match value {
            1 => Hello,
            2 => HelloAck,
            3 => Ack,
            4 => Ping,
            5 => Pong,
            6 => Bye,
            10 => PenBatch,
            11 => TouchFrame,
            12 => KeyEvent,
            13 => ProfileSync,
            14 => DisplayReq,
            15 => DisplayState,
            20 => VideoChunk,
            21 => VideoFeedback,
            _ => return Err(Error::UnknownType),
        })
    }
}

#[derive(Debug, PartialEq, Eq, Clone, Copy)]
pub struct Frame<'a> {
    pub kind: Kind,
    pub flags: u16,
    pub session: u32,
    pub seq: u32,
    pub timestamp_us: u64,
    pub payload: &'a [u8],
}

fn word(data: &[u8], pos: usize) -> u16 {
    u16::from_le_bytes([data[pos], data[pos + 1]])
}

fn dword(data: &[u8], pos: usize) -> u32 {
    u32::from_le_bytes(data[pos..pos + 4].try_into().unwrap())
}

fn unit(data: &[u8], pos: usize) -> bool {
    (0.0..=1.0).contains(&f32::from_bits(dword(data, pos)))
}

fn tilt(data: &[u8], pos: usize) -> bool {
    (-1.571..=1.571).contains(&f32::from_bits(dword(data, pos)))
}

fn profile(p: &[u8]) -> Option<()> {
    let name_len = *p.get(2)? as usize;
    if p[1] > 2 || !(1..=48).contains(&name_len) {
        return None;
    }
    std::str::from_utf8(p.get(3..3 + name_len)?).ok()?;
    let count = *p.get(3 + name_len)?;
    if count > 12 {
        return None;
    }
    let mut slots = &p[4 + name_len..];
    for _ in 0..count {
        let len = *slots.get(3)? as usize;
        if !(1..=24).contains(&len) || !(1..=255).contains(&word(slots, 0)) || slots[2] > 3 {
            return None;
        }
        std::str::from_utf8(slots.get(4..4 + len)?).ok()?;
        slots = &slots[4 + len..];
    }
    slots.is_empty().then_some(())
}

impl<'a> Frame<'a> {
    pub fn decode(data: &'a [u8]) -> Result<Self, Error> {
        if !(OVERHEAD..=MAX_PAYLOAD + OVERHEAD).contains(&data.len()) {
            return Err(Error::Size);
        }
        if &data[..4] != b"ISKP" {
            return Err(Error::Magic);
        }
        if data[4] != 1 {
            return Err(Error::Version);
        }
        if dword(data, 16) as usize != data.len() - OVERHEAD {
            return Err(Error::Length);
        }
        let tail = data.len() - 4;
        if crc32fast::hash(&data[..tail]) != dword(data, tail) {
            return Err(Error::Crc);
        }
        let frame = Self {
            kind: data[5].try_into()?,
            flags: word(data, 6),
            session: dword(data, 8),
            seq: dword(data, 12),
            timestamp_us: u64::from_le_bytes(data[20..28].try_into().unwrap()),
            payload: &data[HEADER..tail],
        };
        frame.validate()?;
        Ok(frame)
    }

    pub fn encode(&self) -> Result<Vec<u8>, Error> {
        self.validate()?;
        let mut data = Vec::with_capacity(OVERHEAD + self.payload.len());
        data.extend_from_slice(b"ISKP\x01");
        data.push(self.kind as u8);
        data.extend_from_slice(&self.flags.to_le_bytes());
        data.extend_from_slice(&self.session.to_le_bytes());
        data.extend_from_slice(&self.seq.to_le_bytes());
        data.extend_from_slice(&(self.payload.len() as u32).to_le_bytes());
        data.extend_from_slice(&self.timestamp_us.to_le_bytes());
        data.extend_from_slice(self.payload);
        data.extend_from_slice(&crc32fast::hash(&data).to_le_bytes());
        Ok(data)
    }

    fn validate(&self) -> Result<(), Error> {
        use Kind::*;
        let p = self.payload;
        if p.len() > MAX_PAYLOAD {
            return Err(Error::Size);
        }
        if self.flags & !3 != 0 {
            return Err(Error::Reserved);
        }
        // Test the full fixed prefix before indexing any field. No arithmetic
        // on attacker-controlled u32 lengths is needed after the frame check.
        let valid = match self.kind {
            Hello => {
                p.len() >= 19
                    && p[18] <= 64
                    && p.len() == 19 + p[18] as usize
                    && std::str::from_utf8(&p[19..]).is_ok()
            }
            HelloAck => {
                p.len() == 24
                    && p[0] <= 4
                    && p[1] <= 3
                    && p[2] <= 1
                    && p[3] == 0
                    && (p[0] != 0 || dword(p, 4) != 0)
            }
            Ack | Ping | Pong => p.len() == 8,
            Bye => p.len() == 1 && p[0] <= 4,
            PenBatch => {
                p.len() >= 10
                    && (1..=48).contains(&word(p, 0))
                    && p[2] <= 4
                    && p[3] <= 7
                    && word(p, 8) == 0
                    && p.len() == 10 + word(p, 0) as usize * 24
                    && p[10..].as_chunks::<24>().0.iter().all(|s| {
                        unit(s, 0) && unit(s, 4) && unit(s, 8) && tilt(s, 12) && tilt(s, 16)
                    })
            }
            TouchFrame => {
                p.len() >= 4
                    && (1..=10).contains(&p[0])
                    && p[1] <= 1
                    && word(p, 2) == 0
                    && p.len() == 4 + p[0] as usize * 16
                    && p[4..]
                        .as_chunks::<16>()
                        .0
                        .iter()
                        .all(|c| c[2] <= 3 && c[3] == 0 && unit(c, 4) && unit(c, 8) && unit(c, 12))
            }
            KeyEvent => {
                p.len() == 8
                    && (1..=255).contains(&word(p, 0))
                    && (1..=3).contains(&p[2])
                    && p[3] <= 7
            }
            ProfileSync => profile(p).is_some(),
            DisplayReq => p.len() == 4 && (1..=3).contains(&p[0]) && p[1] <= 1 && word(p, 2) == 0,
            DisplayState => {
                p.len() == 12
                    && p[0] <= 1
                    && p[1] <= 1
                    && p[2] <= 3
                    && p[3] <= 3
                    && word(p, 4) > 0
                    && word(p, 6) > 0
                    && word(p, 8) > 0
            }
            VideoChunk => {
                p.len() >= 21
                    && word(p, 4) < word(p, 6)
                    && matches!(p[8], 1..=3 | 10)
                    && p[9] <= 7
                    && word(p, 10) > 0
                    && word(p, 12) > 0
                    && word(p, 18) == 0
            }
            VideoFeedback => p.len() == 12 && (1..=3).contains(&p[0]) && p[1..4] == [0; 3],
        };
        valid.then_some(()).ok_or(Error::Payload)
    }
}

/// # Safety
/// `data` must be readable for `len` bytes for the duration of the call.
#[no_mangle]
pub unsafe extern "C" fn isk_validate(data: *const u8, len: u32) -> i32 {
    if data.is_null() || len as usize > MAX_PAYLOAD + OVERHEAD {
        return Error::Size as i32;
    }
    Frame::decode(std::slice::from_raw_parts(data, len as usize)).map_or_else(|e| e as i32, |_| 0)
}
