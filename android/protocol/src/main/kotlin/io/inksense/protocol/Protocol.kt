package io.inksense.protocol

import java.io.DataInputStream
import java.nio.BufferUnderflowException
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.nio.charset.CharacterCodingException
import java.util.zip.CRC32

enum class Type(
    val id: Int,
) {
    HELLO(1),
    HELLO_ACK(2),
    ACK(3),
    PING(4),
    PONG(5),
    BYE(6),
    PEN_BATCH(10),
    TOUCH_FRAME(11),
    KEY_EVENT(12),
    PROFILE_SYNC(13),
    DISPLAY_REQ(14),
    DISPLAY_STATE(15),
    VIDEO_CHUNK(20),
    VIDEO_FEEDBACK(21),
}

const val ACK_REQUIRED = 1
const val RETRANSMIT = 2
private const val MAGIC = 0x504b5349
private const val MAX_PAYLOAD = 65536
private const val HEADER = 28
private const val OVERHEAD = 32

// Preserve all unsigned wire bits (including max-u64 timestamps) in JVM primitives.
data class Frame(
    val type: Type,
    val flags: Int,
    val session: Int,
    val seq: Int,
    val timestampUs: Long,
    val payload: ByteArray,
) {
    fun encode(): ByteArray {
        require(flags in 0..3 && payload.size <= MAX_PAYLOAD)
        validate(type, payload)
        val out = buffer(OVERHEAD + payload.size)
        out
            .putInt(MAGIC)
            .put(1)
            .put(type.id.toByte())
            .putShort(flags.toShort())
            .putInt(session)
            .putInt(seq)
            .putInt(payload.size)
            .putLong(timestampUs)
            .put(payload)
        out.putInt(crc(out.array(), out.position()))
        return out.array()
    }

    companion object {
        fun decode(raw: ByteArray): Frame {
            require(raw.size in OVERHEAD..(MAX_PAYLOAD + OVERHEAD))
            val b = raw.reader()
            require(b.int == MAGIC && b.u8() == 1)
            val id = b.u8()
            val type = requireNotNull(Type.entries.find { it.id == id })
            val flags = b.u16()
            require(flags <= 3)
            val session = b.int
            val seq = b.int
            val size = b.int
            require(size == raw.size - OVERHEAD)
            val timestamp = b.long
            require(b.getInt(raw.size - 4) == crc(raw, raw.size - 4))
            val payload = ByteArray(size).also { b.get(it) }
            validate(type, payload)
            return Frame(type, flags, session, seq, timestamp, payload)
        }

        fun read(input: DataInputStream): Frame {
            val header = ByteArray(HEADER)
            input.readFully(header)
            val size = header.reader().getInt(16)
            require(size in 0..MAX_PAYLOAD)
            val bytes = header.copyOf(OVERHEAD + size)
            input.readFully(bytes, HEADER, size + 4)
            return decode(bytes)
        }
    }
}

fun buffer(size: Int): ByteBuffer = ByteBuffer.allocate(size).order(ByteOrder.LITTLE_ENDIAN)

fun ByteArray.reader(): ByteBuffer = ByteBuffer.wrap(this).order(ByteOrder.LITTLE_ENDIAN)

fun ByteBuffer.u8(): Int = get().toInt() and 255

fun ByteBuffer.u16(): Int = short.toInt() and 65535

private fun crc(
    raw: ByteArray,
    length: Int,
): Int = CRC32().apply { update(raw, 0, length) }.value.toInt()

private fun ByteBuffer.text(range: IntRange): String {
    val length = u8()
    require(length in range && length <= remaining())
    return ByteArray(length).also { get(it) }.decodeToString(throwOnInvalidSequence = true)
}

data class Slot(
    val id: Int,
    val flags: Int,
    val label: String,
)

data class Profile(
    val id: Int,
    val policy: Int,
    val name: String,
    val slots: List<Slot>,
) {
    companion object {
        fun read(input: ByteBuffer): Profile = with(input) {
            val id = u8()
            val policy = u8()
            require(policy <= 2)
            val name = text(1..48)
            val count = u8()
            require(count <= 12)
            val slots =
                List(count) {
                    val command = u16()
                    val flags = u8()
                    require(command in 1..255 && flags <= 3)
                    Slot(command, flags, text(1..24))
                }
            Profile(id, policy, name, slots)
        }
    }
}

@Suppress("CyclomaticComplexMethod") // One exhaustive dispatch table for all fourteen payload layouts.
private fun validate(
    type: Type,
    payload: ByteArray,
) {
    try {
        with(payload.reader()) {
            when (type) {
                Type.HELLO -> {
                    require(remaining() >= 19)
                    position(18)
                    text(0..64)
                }
                Type.HELLO_ACK -> {
                    val status = u8()
                    require(status <= 4 && u8() <= 3 && u8() <= 1 && u8() == 0)
                    val assigned = int
                    require(status != 0 || assigned != 0)
                    require(remaining() == 16)
                    return
                }
                Type.ACK, Type.PING, Type.PONG -> {
                    require(remaining() == 8)
                    return
                }
                Type.BYE -> require(u8() <= 4)
                Type.PEN_BATCH -> validatePen()
                Type.TOUCH_FRAME -> validateTouch()
                Type.KEY_EVENT -> {
                    require(u16() in 1..255 && u8() in 1..3 && u8() <= 7)
                    int
                }
                Type.PROFILE_SYNC -> Profile.read(this)
                Type.DISPLAY_REQ -> require(u8() in 1..3 && u8() <= 1 && u16() == 0)
                Type.DISPLAY_STATE -> {
                    require(u8() <= 1 && u8() <= 1 && u8() <= 3 && u8() <= 3)
                    require(u16() > 0 && u16() > 0 && u16() > 0)
                    u16()
                }
                Type.VIDEO_CHUNK -> {
                    int
                    require(u16() < u16())
                    val codec = u8()
                    require((codec in 1..3 || codec == 10) && u8() <= 7)
                    require(u16() > 0 && u16() > 0)
                    int
                    require(u16() == 0 && hasRemaining())
                    return
                }
                Type.VIDEO_FEEDBACK -> {
                    require(u8() in 1..3 && u8() == 0 && u16() == 0)
                    long
                }
            }
            require(!hasRemaining())
        }
    } catch (failure: BufferUnderflowException) {
        throw IllegalArgumentException("Truncated ISKP payload", failure)
    } catch (failure: CharacterCodingException) {
        throw IllegalArgumentException("Invalid ISKP UTF-8", failure)
    }
}

private fun ByteBuffer.validatePen() {
    val count = u16()
    require(count in 1..48 && u8() <= 4 && u8() <= 7)
    int
    require(u16() == 0)
    repeat(count) {
        repeat(3) { require(float in 0f..1f) }
        repeat(2) { require(float in -1.571f..1.571f) }
        int
    }
}

private fun ByteBuffer.validateTouch() {
    val count = u8()
    require(count in 1..10 && u8() <= 1 && u16() == 0)
    repeat(count) {
        u16()
        require(u8() <= 3 && u8() == 0)
        repeat(3) { require(float in 0f..1f) }
    }
}
