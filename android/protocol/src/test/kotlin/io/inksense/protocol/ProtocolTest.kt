package io.inksense.protocol

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertThrows
import org.junit.Test
import java.io.File
import java.util.HexFormat

class ProtocolTest {
    @Test
    fun vectors() {
        var good = 0
        var bad = 0
        File(System.getProperty("vectors")).forEachLine { line ->
            if (line.isBlank() || line.startsWith('#')) return@forEachLine
            val fields = line.split('|')
            val bytes = fields[2].chunked(2).map { it.toInt(16).toByte() }.toByteArray()
            if (fields[0] == "OK") {
                val frame = Frame.decode(bytes)
                assertEquals(fields[1], fields[3].toInt(), frame.type.id)
                assertEquals(fields[1], fields[4], frame.scalarSummary())
                val header = "session=${frame.session.toUInt()};seq=${frame.seq.toUInt()};" +
                    "ts=${frame.timestampUs.toULong()};flags=${frame.flags}"
                assertEquals(fields[1], fields[5], header)
                assertArrayEquals(fields[1], bytes, frame.encode())
                val input = java.io.DataInputStream(bytes.inputStream())
                assertArrayEquals(bytes, Frame.read(input).encode())
                good++
            } else {
                assertThrows(fields[1], IllegalArgumentException::class.java) { Frame.decode(bytes) }
                bad++
            }
        }
        assertEquals(27, good)
        assertEquals(21, bad)
    }

    // Match the generator's fifth column independently of the raw byte round trip.
    private fun Frame.scalarSummary(): String = with(payload.reader()) {
        when (type) {
            Type.HELLO -> {
                val fields = "w=${u16()};h=${u16()};hz=${u16()};caps=${int.toUInt()};token=${long.toULong()}"
                val name = ByteArray(u8()).also { get(it) }
                "$fields;nameHex=${HexFormat.of().formatHex(name)}"
            }
            Type.HELLO_ACK -> {
                val fields = "status=${u8()};codec=${u8()};displayMode=${u8()}"
                u8() // reserved
                "$fields;assignedSession=${int.toUInt()};streamW=${u16()};streamH=${u16()};fps=${u16()};" +
                    "videoPort=${u16()};hostCaps=${int.toUInt()};watchdogMs=${int.toUInt()}"
            }
            Type.ACK -> "ackedSeq=${int.toUInt()};status=${int.toUInt()}"
            Type.PING, Type.PONG -> "clientTs=${long.toULong()}"
            Type.BYE -> "reason=${u8()}"
            Type.PEN_BATCH -> "count=${u16()};action=${u8()};flags=${u8()};batchId=${int.toUInt()}"
            Type.TOUCH_FRAME -> "count=${u8()};touchFlags=${u8()}"
            Type.KEY_EVENT -> "cmdId=${u16()};action=${u8()};mods=${u8()};param=$int"
            Type.PROFILE_SYNC -> {
                val profile = Profile.read(this)
                val name = HexFormat.of().formatHex(profile.name.encodeToByteArray())
                "profileId=${profile.id};touchPolicy=${profile.policy};nameHex=$name;slotCount=${profile.slots.size}"
            }
            Type.DISPLAY_REQ -> "reqType=${u8()};value=${u8()}"
            Type.DISPLAY_STATE ->
                "displayMode=${u8()};orientation=${u8()};codec=${u8()};stateFlags=${u8()};" +
                    "streamW=${u16()};streamH=${u16()};fps=${u16()};dpi=${u16()}"
            Type.VIDEO_CHUNK ->
                "frameId=${int.toUInt()};chunk=${u16()}/${u16()};codec=${u8()};flags=${u8()};" +
                    "w=${u16()};h=${u16()};dataLen=${payload.size - 20}"
            Type.VIDEO_FEEDBACK -> "type=${u8()};lastFrame=${getInt(4).toUInt()};decodeUs=${getInt(8).toUInt()}"
        }
    }
}
