//! Normalize MFT output to Annex B and keep parameter sets for lost-frame
//! recovery. Config is sent inline with IDR so late decoders can start.
#[derive(Default)]
pub(super) struct Headers {
    vps: Vec<u8>,
    sps: Vec<u8>,
    pps: Vec<u8>,
}

fn parse_units(data: &[u8]) -> Option<Vec<&[u8]>> {
    if data.starts_with(&[0, 0, 0, 1]) || data.starts_with(&[0, 0, 1]) {
        let mut parts = Vec::new();
        let mut start = None;
        let mut zeros = 0;
        for (i, &byte) in data.iter().enumerate() {
            if byte == 0 {
                zeros += 1;
            } else {
                if zeros >= 2 && byte == 1 {
                    if let Some(last) = start {
                        if last >= i - zeros {
                            return None;
                        }
                        parts.push(&data[last..i - zeros]);
                    }
                    start = Some(i + 1);
                }
                zeros = 0;
            }
        }
        let start = start?;
        if start >= data.len() {
            return None;
        }
        parts.push(&data[start..]);
        return Some(parts);
    }
    // Some encoders use a 4-byte big-endian NAL size prefix.
    let mut data = data;
    let mut parts = Vec::new();
    while !data.is_empty() {
        let n = u32::from_be_bytes(data.get(..4)?.try_into().ok()?) as usize;
        if n == 0 {
            return None;
        }
        data = &data[4..];
        parts.push(data.get(..n)?);
        data = &data[n..];
    }
    Some(parts)
}

impl Headers {
    pub fn normalize(&mut self, data: &[u8], hevc: bool, mut key: bool) -> Option<(Vec<u8>, bool)> {
        let parts = parse_units(data)?;
        let mut out = Vec::with_capacity(data.len() + 128);
        let mut picture = false;
        let mut has_sps = false;
        let mut has_pps = false;
        let mut has_vps = false;
        for unit in parts {
            let kind = if hevc {
                (unit[0] >> 1) & 63
            } else {
                unit[0] & 31
            };
            match (hevc, kind) {
                (true, 32) => {
                    self.vps = unit.to_vec();
                    has_vps = true;
                }
                (true, 33) | (false, 7) => {
                    self.sps = unit.to_vec();
                    has_sps = true;
                }
                (true, 34) | (false, 8) => {
                    self.pps = unit.to_vec();
                    has_pps = true;
                }
                (true, 0..=31) | (false, 1..=5) => {
                    key |= if hevc {
                        (16..=21).contains(&kind)
                    } else {
                        kind == 5
                    };
                    picture = true;
                }
                _ => {}
            }
            out.extend_from_slice(&[0, 0, 0, 1]);
            out.extend_from_slice(unit);
        }
        if !picture {
            return Some((Vec::new(), false));
        }
        if key && !(has_sps && has_pps && (!hevc || has_vps)) {
            if self.sps.is_empty() || self.pps.is_empty() || (hevc && self.vps.is_empty()) {
                return None;
            }
            let mut full = Vec::with_capacity(out.len() + 128);
            for param in [&self.vps, &self.sps, &self.pps] {
                if !param.is_empty() {
                    full.extend_from_slice(&[0, 0, 0, 1]);
                    full.extend_from_slice(param);
                }
            }
            full.extend_from_slice(&out);
            out = full;
        }
        Some((out, key))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn repeats_parameter_sets_on_idr() {
        let mut h = Headers::default();
        let sps_pps = [0, 0, 1, 0x67, 0xab, 0, 0, 0, 1, 0x68, 0xcd];
        assert!(h.normalize(&sps_pps, false, false).unwrap().0.is_empty());
        let (data, key) = h
            .normalize(&[0, 0, 0, 2, 0x65, 0xde], false, false)
            .unwrap();
        assert!(key);
        assert_eq!(
            data,
            [0, 0, 0, 1, 0x67, 0xab, 0, 0, 0, 1, 0x68, 0xcd, 0, 0, 0, 1, 0x65, 0xde]
        );
        assert!(h.normalize(&[0, 0, 0, 8, 0xff], false, false).is_none());
        assert!(h.normalize(&[0, 0, 0, 1], false, false).is_none());
    }

    #[test]
    fn hevc_parameter_sets_and_non_idr() {
        let mut h = Headers::default();
        let data = [
            0, 0, 0, 1, 64, 1, 0, 0, 0, 1, 66, 1, 0, 0, 0, 1, 68, 1, 0, 0, 0, 1, 38, 1,
        ];
        assert_eq!(h.normalize(&data, true, false), Some((data.to_vec(), true)));
        assert_eq!(
            h.normalize(&data[18..], true, false),
            Some((data.to_vec(), true))
        );
        assert_eq!(
            h.normalize(&[0, 0, 1, 2, 1], true, false),
            Some((vec![0, 0, 0, 1, 2, 1], false))
        );
    }
}
