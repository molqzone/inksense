"""Deterministic golden-vector generator for ISKP v1 (InkSense Pen & Display Protocol).

Vectors format (UTF-8 text, LF newlines):
  OK|<id>|<hex_frame>|<msgType>|<field1>=<val1>;...|session=<sid>;seq=<seq>;ts=<ts>;flags=<flags>
  BAD|<id>|<hex_frame>|<reason>

Rules verified by every language binding (Rust cargo test, C# host self-test, Kotlin JVM test):
  - OK: decode succeeds, msgType & header fields match, scalar summary fields match, and
        re-encoding the decoded message yields byte-identical output to <hex_frame>.
  - BAD: decode MUST reject with a non-zero error code (never partially decode or inject).
"""
import argparse
import json
import math
import os
import struct
import zlib

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SPEC = json.load(open(os.path.join(ROOT, "protocol", "protocol-v1.json"), encoding="utf-8"))
MAGIC = bytes.fromhex(SPEC["magicHex"])
VER = SPEC["version"]
HDR_SIZE = SPEC["headerSize"]
CRC_SIZE = SPEC["crcSize"]
OVERHEAD = HDR_SIZE + CRC_SIZE
HDR_FMT = "<4sBBHIIIQ"  # 4+1+1+2+4+4+4+8 = 28 bytes
assert struct.calcsize(HDR_FMT) == HDR_SIZE


def crc32(b: bytes) -> int:
    return zlib.crc32(b) & 0xFFFFFFFF


def is_finite_in_range(v: float, lo: float, hi: float) -> bool:
    return math.isfinite(v) and lo <= v <= hi


def pack_frame(msg_type: int, payload: bytes, session_id: int, seq: int, ts: int, flags: int = 0) -> bytes:
    hdr = struct.pack(HDR_FMT, MAGIC, VER, msg_type, flags, session_id, seq, len(payload), ts)
    body = hdr + payload
    return body + struct.pack("<I", crc32(body))


def unpack_frame(frame: bytes):
    if len(frame) < OVERHEAD or len(frame) > OVERHEAD + SPEC["maxPayloadLen"]:
        raise ValueError("1: bad total length")
    magic, ver, mt, flags, sid, seq, plen, ts = struct.unpack_from(HDR_FMT, frame, 0)
    if magic != MAGIC:
        raise ValueError("2: bad magic")
    if ver != VER:
        raise ValueError("3: bad version")
    if plen != len(frame) - OVERHEAD:
        raise ValueError("4: payload length mismatch")
    body = frame[:-CRC_SIZE]
    (exp_crc,) = struct.unpack_from("<I", frame, len(frame) - CRC_SIZE)
    if crc32(body) != exp_crc:
        raise ValueError("5: crc mismatch")
    p = frame[HDR_SIZE:-CRC_SIZE]

    if mt == 1:  # HELLO
        if len(p) < SPEC["helloFixedSize"]:
            raise ValueError("8: hello too short")
        w, h, hz, caps, token, nlen = struct.unpack_from("<HHHIQB", p, 0)
        if nlen > SPEC["helloMaxNameLen"] or len(p) != SPEC["helloFixedSize"] + nlen:
            raise ValueError("8: hello nameLen mismatch")
        name = p[SPEC["helloFixedSize"]:SPEC["helloFixedSize"] + nlen]
        fields = f"w={w};h={h};hz={hz};caps={caps};token={token};nameHex={name.hex()}"

    elif mt == 2:  # HELLO_ACK
        if len(p) != SPEC["helloAckSize"]:
            raise ValueError("8: hello_ack length")
        st, codec, dmode, _res, asid, sw, sh, sfps, vport, hcaps, wd = struct.unpack_from("<BBBBIHHHHII", p, 0)
        if st > 4 or codec > 3 or dmode > 1 or (st == 0 and asid == 0):
            raise ValueError("8: hello_ack enum/session invalid")
        fields = (
            f"status={st};codec={codec};displayMode={dmode};assignedSession={asid};"
            f"streamW={sw};streamH={sh};fps={sfps};videoPort={vport};hostCaps={hcaps};watchdogMs={wd}"
        )

    elif mt == 3:  # ACK
        if len(p) != 8:
            raise ValueError("8: ack length")
        acked_seq, st = struct.unpack_from("<II", p, 0)
        fields = f"ackedSeq={acked_seq};status={st}"

    elif mt in (4, 5):  # PING / PONG
        if len(p) != 8:
            raise ValueError("8: ping/pong length")
        (cts,) = struct.unpack_from("<Q", p, 0)
        fields = f"clientTs={cts}"

    elif mt == 6:  # BYE
        if len(p) != 1:
            raise ValueError("8: bye length")
        reason = p[0]
        if reason > 4:
            raise ValueError("8: bye reason invalid")
        fields = f"reason={reason}"

    elif mt == 10:  # PEN_BATCH
        if len(p) < SPEC["penBatchPayloadHeaderSize"]:
            raise ValueError("8: pen header short")
        cnt, action, bflags, bid, _res = struct.unpack_from("<HBBIH", p, 0)
        if not (1 <= cnt <= SPEC["penBatchMaxSamples"]) or action > 4:
            raise ValueError("8: pen count or action invalid")
        if len(p) != SPEC["penBatchPayloadHeaderSize"] + cnt * SPEC["penSampleSize"]:
            raise ValueError("8: pen payload length mismatch")
        max_tilt = SPEC["penMaxTiltRad"]
        off = SPEC["penBatchPayloadHeaderSize"]
        for _ in range(cnt):
            nx, ny, pr, tx, ty, dt = struct.unpack_from("<fffffI", p, off)
            off += SPEC["penSampleSize"]
            if not (
                is_finite_in_range(nx, 0.0, 1.0)
                and is_finite_in_range(ny, 0.0, 1.0)
                and is_finite_in_range(pr, 0.0, 1.0)
                and is_finite_in_range(tx, -max_tilt, max_tilt)
                and is_finite_in_range(ty, -max_tilt, max_tilt)
            ):
                raise ValueError("8: pen sample float invalid/out-of-range")
        fields = f"count={cnt};action={action};flags={bflags};batchId={bid}"

    elif mt == 11:  # TOUCH_FRAME
        if len(p) < SPEC["touchFrameHeaderSize"]:
            raise ValueError("8: touch header short")
        cnt, tflags, _res = struct.unpack_from("<BBH", p, 0)
        if not (1 <= cnt <= SPEC["touchMaxContacts"]):
            raise ValueError("8: touch count invalid")
        if len(p) != SPEC["touchFrameHeaderSize"] + cnt * SPEC["touchContactSize"]:
            raise ValueError("8: touch payload length mismatch")
        off = SPEC["touchFrameHeaderSize"]
        for _ in range(cnt):
            _pid, act, _r, nx, ny, rad = struct.unpack_from("<HBBfff", p, off)
            off += SPEC["touchContactSize"]
            if act > 3:
                raise ValueError("8: touch action invalid")
            if not (
                is_finite_in_range(nx, 0.0, 1.0)
                and is_finite_in_range(ny, 0.0, 1.0)
                and is_finite_in_range(rad, 0.0, 1.0)
            ):
                raise ValueError("8: touch float invalid/out-of-range")
        fields = f"count={cnt};touchFlags={tflags}"

    elif mt == 12:  # KEY_EVENT
        if len(p) != 8:
            raise ValueError("8: key length")
        cmd, action, mods, param = struct.unpack_from("<HBBi", p, 0)
        if not (1 <= action <= 3):
            raise ValueError("8: key action invalid")
        fields = f"cmdId={cmd};action={action};mods={mods};param={param}"

    elif mt == 13:  # PROFILE_SYNC
        if len(p) < 4:
            raise ValueError("8: profile too short")
        pid, tpol, nlen = struct.unpack_from("<BBB", p, 0)
        if tpol > 2 or not (1 <= nlen <= SPEC["profileMaxNameLen"]):
            raise ValueError("8: profile header invalid")
        off = 3 + nlen
        if off >= len(p):
            raise ValueError("8: profile truncated before slotCount")
        name_hex = p[3:off].hex()
        slot_cnt = p[off]
        off += 1
        if slot_cnt > SPEC["profileMaxSlots"]:
            raise ValueError("8: profile slotCount too large")
        for _ in range(slot_cnt):
            if off + 4 > len(p):
                raise ValueError("8: profile slot header truncated")
            _cid, _sflags, llen = struct.unpack_from("<HBB", p, off)
            off += 4
            if not (1 <= llen <= SPEC["profileMaxSlotLabelLen"]) or off + llen > len(p):
                raise ValueError("8: profile slot label invalid/truncated")
            off += llen
        if off != len(p):
            raise ValueError("8: profile trailing bytes")
        fields = f"profileId={pid};touchPolicy={tpol};nameHex={name_hex};slotCount={slot_cnt}"

    elif mt == 14:  # DISPLAY_REQ
        if len(p) != 4:
            raise ValueError("8: display_req length")
        rtype, val, _res = struct.unpack_from("<BBH", p, 0)
        if not (1 <= rtype <= 3) or val > 1:
            raise ValueError("8: display_req enum invalid")
        fields = f"reqType={rtype};value={val}"

    elif mt == 15:  # DISPLAY_STATE
        if len(p) != 12:
            raise ValueError("8: display_state length")
        dmode, orient, codec, sflags, sw, sh, sfps, dpi = struct.unpack_from("<BBBBHHHH", p, 0)
        if dmode > 1 or orient > 1 or codec > 3 or sw == 0 or sh == 0 or sfps == 0:
            raise ValueError("8: display_state invalid")
        fields = (
            f"displayMode={dmode};orientation={orient};codec={codec};stateFlags={sflags};"
            f"streamW={sw};streamH={sh};fps={sfps};dpi={dpi}"
        )

    elif mt == 20:  # VIDEO_CHUNK
        if len(p) < SPEC["videoChunkHeaderSize"] + 1:
            raise ValueError("8: video chunk too short")
        fid, cidx, ccnt, codec, fflags, w, h, tx, ty, _res = struct.unpack_from("<IHHBBHHHHH", p, 0)
        if ccnt == 0 or cidx >= ccnt or codec not in (1, 2, 3, 10) or w == 0 or h == 0:
            raise ValueError("8: video chunk header invalid")
        dlen = len(p) - SPEC["videoChunkHeaderSize"]
        fields = f"frameId={fid};chunk={cidx}/{ccnt};codec={codec};flags={fflags};w={w};h={h};dataLen={dlen}"

    elif mt == 21:  # VIDEO_FEEDBACK
        if len(p) != 12:
            raise ValueError("8: video feedback length")
        ftype = p[0]
        last_fid, dec_us = struct.unpack_from("<II", p, 4)
        if not (1 <= ftype <= 3):
            raise ValueError("8: video feedback type invalid")
        fields = f"type={ftype};lastFrame={last_fid};decodeUs={dec_us}"

    else:
        raise ValueError("7: unknown msgType")

    re_frame = pack_frame(mt, p, sid, seq, ts, flags)
    assert re_frame == frame, "internal generator roundtrip mismatch"
    return mt, fields, sid, seq, ts, flags


def gen(check=False):
    ok_lines = []
    seq_counter = 100
    ts_base = 1720000000000000
    default_sid = 0x10203040

    def add_ok(name, mt, payload, sid=default_sid, flags=0):
        nonlocal seq_counter
        seq_counter += 1
        fr = pack_frame(mt, payload, sid, seq_counter, ts_base + seq_counter * 1000, flags=flags)
        decoded_mt, fields, r_sid, r_seq, r_ts, r_flags = unpack_frame(fr)
        assert decoded_mt == mt
        ok_lines.append(
            f"OK|{name}|{fr.hex()}|{mt}|{fields}|session={r_sid};seq={r_seq};ts={r_ts};flags={r_flags}"
        )

    # 1) HELLO (USB MatePad 11.5S + UTF-8 Chinese + empty name)
    name_ascii = b"MatePad-11.5S"
    add_ok(
        "hello_matepad_usb",
        1,
        struct.pack("<HHHIQB", 2800, 1840, 144, 0xFF, 0, len(name_ascii)) + name_ascii,
        sid=0,
        flags=1,
    )
    name_cn = "华为平板M-Pencil".encode("utf-8")
    add_ok(
        "hello_utf8_wifi_token",
        1,
        struct.pack("<HHHIQB", 2800, 1840, 120, 0x7F, 0xCAFEBABE12345678, len(name_cn)) + name_cn,
        sid=0,
        flags=1,
    )
    add_ok("hello_empty_name", 1, struct.pack("<HHHIQB", 1920, 1080, 60, 0x02, 0, 0), sid=0)

    # 2) HELLO_ACK (Extended 3:2 HEVC + Pairing required)
    add_ok(
        "hello_ack_ok_extended",
        2,
        struct.pack("<BBBBIHHHHII", 0, 2, 1, 0, default_sid, 2100, 1380, 120, 19528, 0x0F, 800),
        sid=default_sid,
    )
    add_ok(
        "hello_ack_pairing_required",
        2,
        struct.pack("<BBBBIHHHHII", 1, 0, 0, 0, 0, 0, 0, 0, 19528, 0x0F, 800),
        sid=0,
    )

    # 3) ACK / PING / PONG / BYE
    add_ok("ack_basic", 3, struct.pack("<II", 101, 0))
    add_ok("ping_basic", 4, struct.pack("<Q", 987654321012345))
    add_ok("pong_basic", 5, struct.pack("<Q", 987654321012345))
    add_ok("ping_max_u64", 4, struct.pack("<Q", 0xFFFFFFFFFFFFFFFF))
    add_ok("bye_normal", 6, struct.pack("<B", 0), flags=1)

    # 10) PEN_BATCH (single down with ACK, multi-point with dtUs & tilt, max 48, hover, leave)
    p1 = struct.pack("<HBBIH", 1, 1, 0, 9001, 0) + struct.pack("<fffffI", 0.25, 0.75, 0.123456, 0.0, 0.0, 0)
    add_ok("pen_single_down_ack", 10, p1, flags=1)

    pts = []
    for i in range(5):
        nx = 0.1 + i * 0.2
        ny = 0.8 - i * 0.15
        pr = 0.05 * (i + 1)
        tx = 0.2 * (i - 2)
        ty = -0.3
        dt = i * 4166  # ~240Hz historical samples
        pts.append(struct.pack("<fffffI", nx, ny, pr, tx, ty, dt))
    add_ok("pen_multi_tilt_dt", 10, struct.pack("<HBBIH", 5, 0, 3, 424242, 0) + b"".join(pts))

    big_pts = [
        struct.pack("<fffffI", (i % 17) / 16.0, (i % 13) / 12.0, i / 48.0, i * 0.01, -i * 0.01, i * 1000)
        for i in range(48)
    ]
    add_ok("pen_max_48_up", 10, struct.pack("<HBBIH", 48, 2, 0, 77, 0) + b"".join(big_pts), flags=1)
    add_ok(
        "pen_hover_double_tap",
        10,
        struct.pack("<HBBIH", 1, 3, 4, 88, 0) + struct.pack("<fffffI", 0.5, 0.5, 0.0, 0.1, -0.1, 0),
    )
    add_ok(
        "pen_leave",
        10,
        struct.pack("<HBBIH", 1, 4, 0, 89, 0) + struct.pack("<fffffI", 0.0, 0.0, 0.0, 0.0, 0.0, 0),
    )

    # 11) TOUCH_FRAME (2-finger pinch zoom)
    t_contacts = struct.pack("<HBBfff", 1, 0, 0, 0.4, 0.5, 0.02) + struct.pack("<HBBfff", 2, 0, 0, 0.6, 0.5, 0.02)
    add_ok("touch_two_finger_move", 11, struct.pack("<BBH", 2, 0, 0) + t_contacts)
    add_ok(
        "touch_cancel_all",
        11,
        struct.pack("<BBH", 1, 1, 0) + struct.pack("<HBBfff", 1, 3, 0, 0.5, 0.5, 0.0),
        flags=1,
    )

    # 12) KEY_EVENT (including negative signed param for zoom out & pen double-tap)
    add_ok("key_undo_tap", 12, struct.pack("<HBBi", 1, 3, 0, 0), flags=1)
    add_ok("key_nav_hold_down", 12, struct.pack("<HBBi", 3, 1, 2, 0), flags=1)
    add_ok("key_zoom_step_neg", 12, struct.pack("<HBBi", 14, 3, 1, -2), flags=1)
    add_ok("key_pen_double_tap", 12, struct.pack("<HBBi", 15, 3, 0, 0), flags=1)

    # 13) PROFILE_SYNC (Blender preset with built-in + custom user slot 100)
    pname = b"Blender 5.x"
    slots = [
        (1, 0, "撤销".encode("utf-8")),
        (3, 1, "旋转视角".encode("utf-8")),
        (100, 0, "编辑模式".encode("utf-8")),
    ]
    ps_buf = bytearray(struct.pack("<BBB", 3, 1, len(pname)) + pname + bytes([len(slots)]))
    for cid, sflags, lbl in slots:
        ps_buf += struct.pack("<HBB", cid, sflags, len(lbl)) + lbl
    add_ok("profile_sync_blender", 13, bytes(ps_buf), flags=1)

    # 14) DISPLAY_REQ & 15) DISPLAY_STATE (Portrait 2:3 toggle + HDR tonemapped SDR)
    add_ok("display_req_portrait", 14, struct.pack("<BBH", 1, 1, 0), flags=1)
    add_ok("display_state_portrait_175dpi", 15, struct.pack("<BBBBHHHH", 1, 1, 2, 3, 1380, 2100, 120, 175), flags=1)

    # 20) VIDEO_CHUNK (HEVC IDR + lossless still refinement tile)
    hevc_sample = bytes.fromhex("000000012601af084200ff")
    add_ok(
        "video_hevc_idr_chunk",
        20,
        struct.pack("<IHHBBHHHHH", 42, 0, 1, 2, 1, 2100, 1380, 0, 0, 0) + hevc_sample,
    )
    still_tile = bytes.fromhex("89504e470d0a1a0a0000000d49484452")
    add_ok(
        "video_still_refinement_tile",
        20,
        struct.pack("<IHHBBHHHHH", 43, 0, 2, 10, 2, 512, 512, 100, 200, 0) + still_tile,
    )

    # 21) VIDEO_FEEDBACK
    add_ok("video_feedback_idr", 21, struct.pack("<BBBBII", 1, 0, 0, 0, 41, 6200), flags=1)

    # BAD vectors (must be rejected cleanly by every decoder)
    bad_lines = []

    def add_bad(name, frame, reason):
        try:
            unpack_frame(frame)
            raise AssertionError(f"BAD vector '{name}' unexpectedly passed unpack_frame!")
        except ValueError:
            pass
        bad_lines.append(f"BAD|{name}|{frame.hex()}|{reason}")

    good_pen = bytes.fromhex(ok_lines[10].split("|")[2])
    add_bad("too_short_12bytes", b"ISKP\x01\x01\x00\x00\x00\x00\x00\x00", "too_short")
    add_bad("bad_magic", b"XXXX" + good_pen[4:], "bad_magic")

    bad_ver = bytearray(good_pen)
    bad_ver[4] = 2
    bad_ver[-4:] = struct.pack("<I", crc32(bytes(bad_ver[:-4])))
    add_bad("bad_version_2", bytes(bad_ver), "bad_version")

    bad_len = bytearray(good_pen)
    struct.pack_into("<I", bad_len, 16, 999)
    bad_len[-4:] = struct.pack("<I", crc32(bytes(bad_len[:-4])))
    add_bad("payload_len_mismatch", bytes(bad_len), "len_mismatch")

    corrupt_crc = bytearray(good_pen)
    corrupt_crc[-1] ^= 0xFF
    add_bad("corrupted_crc", bytes(corrupt_crc), "bad_crc")

    bad_type = bytearray(good_pen)
    bad_type[5] = 99
    bad_type[-4:] = struct.pack("<I", crc32(bytes(bad_type[:-4])))
    add_bad("unknown_msg_type_99", bytes(bad_type), "unknown_type")

    add_bad("pen_count_zero", pack_frame(10, struct.pack("<HBBIH", 0, 0, 0, 0, 0), default_sid, 10, 100), "count_zero")
    p49 = struct.pack("<HBBIH", 49, 0, 0, 0, 0) + b"\x00" * (49 * 24)
    add_bad("pen_count_49_exceeds_max", pack_frame(10, p49, default_sid, 11, 101), "count_too_large")
    p_nan = struct.pack("<HBBIH", 1, 0, 0, 0, 0) + struct.pack("<fffffI", float("nan"), 0.5, 0.5, 0.0, 0.0, 0)
    add_bad("pen_nan_coord", pack_frame(10, p_nan, default_sid, 12, 102), "pen_nan")
    p_oob = struct.pack("<HBBIH", 1, 0, 0, 0, 0) + struct.pack("<fffffI", 1.5, 0.5, 0.5, 0.0, 0.0, 0)
    add_bad("pen_coord_out_of_range", pack_frame(10, p_oob, default_sid, 13, 103), "pen_oob")
    p_act = struct.pack("<HBBIH", 1, 9, 0, 0, 0) + struct.pack("<fffffI", 0.5, 0.5, 0.5, 0.0, 0.0, 0)
    add_bad("pen_invalid_action_9", pack_frame(10, p_act, default_sid, 14, 104), "pen_bad_action")

    add_bad("touch_count_zero", pack_frame(11, struct.pack("<BBH", 0, 0, 0), default_sid, 15, 105), "touch_count_zero")
    add_bad("key_wrong_len_6", pack_frame(12, b"\x01\x00\x03\x00\x00\x00", default_sid, 16, 106), "key_len")
    add_bad("key_invalid_action_0", pack_frame(12, struct.pack("<HBBi", 1, 0, 0, 0), default_sid, 17, 107), "key_action")
    add_bad(
        "hello_namelen_100",
        pack_frame(1, struct.pack("<HHHIQB", 2800, 1840, 144, 0, 0, 100) + b"a" * 100, 0, 18, 108),
        "hello_namelen",
    )
    add_bad(
        "video_chunk_idx_ge_count",
        pack_frame(20, struct.pack("<IHHBBHHHHH", 1, 2, 2, 2, 0, 1920, 1080, 0, 0, 0) + b"\xaa", default_sid, 19, 109),
        "video_chunk_bounds",
    )
    add_bad(
        "video_chunk_empty_data",
        pack_frame(20, struct.pack("<IHHBBHHHHH", 1, 0, 1, 2, 0, 1920, 1080, 0, 0, 0), default_sid, 20, 110),
        "video_empty_data",
    )
    add_bad(
        "profile_truncated_slot",
        pack_frame(13, struct.pack("<BBB", 1, 0, 2) + b"PS" + bytes([1, 1, 0, 0, 5]) + b"ab", default_sid, 21, 111),
        "profile_truncated",
    )
    add_bad(
        "hello_ack_zero_session_on_ok",
        pack_frame(2, struct.pack("<BBBBIHHHHII", 0, 2, 1, 0, 0, 2100, 1380, 120, 19528, 0x0F, 800), 0, 22, 112),
        "hello_ack_zero_session",
    )
    add_bad(
        "display_req_bad_type",
        pack_frame(14, struct.pack("<BBH", 9, 0, 0), default_sid, 23, 113),
        "display_req_type",
    )
    add_bad(
        "display_state_zero_dim",
        pack_frame(15, struct.pack("<BBBBHHHH", 1, 0, 2, 0, 0, 1380, 120, 150), default_sid, 24, 114),
        "display_state_zero_dim",
    )

    out = "\n".join(ok_lines + bad_lines) + "\n"
    out_path = os.path.join(ROOT, "protocol", "vectors", "vectors.txt")
    if check:
        with open(out_path, "rb") as f:
            if f.read() != out.encode("utf-8"):
                raise SystemExit("Golden vectors differ. Review changes before regenerating.")
        print(f"Verified {len(ok_lines)} OK vectors and {len(bad_lines)} BAD vectors")
        return
    with open(out_path, "w", encoding="utf-8", newline="\n") as f:
        f.write(out)
    print(f"Wrote {len(ok_lines)} OK vectors and {len(bad_lines)} BAD vectors to {out_path}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true", help="verify the committed vectors without writing")
    gen(parser.parse_args().check)
