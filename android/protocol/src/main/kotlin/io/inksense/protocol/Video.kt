package io.inksense.protocol

data class VideoFrame(
    val id: Int,
    val codec: Int,
    val flags: Int,
    val width: Int,
    val height: Int,
    val bytes: ByteArray,
) {
    val keyFrame: Boolean get() = flags and 1 != 0
}

// Never deliver incomplete or reordered P-frames to MediaCodec. Dropping the old
// frame on the next frame's first packet bounds memory even during packet loss.
class VideoAssembler(
    private val onLoss: () -> Unit,
) {
    private var lastId: Int? = null
    private var chunks = arrayOfNulls<ByteArray>(0)
    private var received = 0
    private var total = 0
    private var meta = byteArrayOf()
    private var lost = false

    fun accept(payload: ByteArray): VideoFrame? {
        val b = payload.reader()
        val id = b.int
        val index = b.u16()
        val count = b.u16()
        val codec = b.u8()
        val flags = b.u8()
        val width = b.u16()
        val height = b.u16()
        if (!selectFrame(id, count, payload) || !canStore(payload, index, count, width, height)) return null
        val chunk = payload.copyOfRange(20, payload.size)
        chunks[index] = chunk
        total += chunk.size
        received++
        if (received != count) return null

        if (flags and 1 != 0) lost = false
        if (lost && codec != 10) {
            onLoss()
            return null
        }
        val data =
            if (count == 1) {
                chunk
            } else {
                val result = ByteArray(total)
                var offset = 0
                chunks.forEach { part ->
                    checkNotNull(part).copyInto(result, offset)
                    offset += part.size
                }
                result
            }
        chunks.fill(null)
        return VideoFrame(id, codec, flags, width, height, data)
    }

    private fun canStore(payload: ByteArray, index: Int, count: Int, width: Int, height: Int): Boolean {
        if (count != chunks.size || index !in chunks.indices || chunks[index] != null || received == count) return false
        if (meta.indices.any { meta[it] != payload[it + 8] }) return false
        return width.toLong() * height <= 16_777_216L && total + payload.size <= 32 * 1024 * 1024
    }

    private fun selectFrame(id: Int, count: Int, payload: ByteArray): Boolean {
        val previous = lastId
        if (previous != null && id - previous < 0) return false
        if (previous != id) {
            if (previous != null && (received < chunks.size || id - previous != 1)) lost = true
            lastId = id
            chunks = arrayOfNulls(count)
            meta = payload.copyOfRange(8, 20)
            total = 0
            received = 0
        }
        return true
    }
}

fun pairedToken(
    initial: Long,
    session: Int,
): Long {
    val seed = buffer(12).putLong(initial).putInt(session).array()
    return java.security.MessageDigest
        .getInstance("SHA-256")
        .digest(seed)
        .reader()
        .long
}
