package io.inksense.protocol

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertThrows
import org.junit.Test

class VideoTest {
    private fun chunk(id: Int, index: Int, count: Int, key: Boolean = false, width: Int = 1600) = buffer(21)
        .putInt(id).putShort(index.toShort()).putShort(count.toShort())
        .put(1).put(if (key) 1 else 0).putShort(width.toShort()).putShort(1000)
        .putInt(0).putShort(0).put(index.toByte()).array()

    @Test
    fun rejectsDuplicatesAndInconsistentFragments() {
        val rx = VideoAssembler { error("Unexpected IDR request") }
        assertNull(rx.accept(chunk(41, 1, 2)))
        assertNull(rx.accept(chunk(41, 1, 2)))
        assertNull(rx.accept(chunk(41, 0, 2, width = 1920)))
        assertArrayEquals(byteArrayOf(0, 1), rx.accept(chunk(41, 0, 2))!!.bytes)
        assertNull(rx.accept(chunk(41, 0, 2)))
    }

    @Test
    fun skipsDamagedGopUntilIdrAcrossWrap() {
        var dropped = 0
        val rx = VideoAssembler { dropped++ }
        assertNull(rx.accept(chunk(-1, 0, 2)))
        assertNull(rx.accept(chunk(0, 0, 1)))
        assertEquals(1, dropped)
        assertNull(rx.accept(chunk(-1, 1, 2)))
        assertEquals(1, rx.accept(chunk(1, 0, 1, key = true))?.id)
        assertEquals(2, rx.accept(chunk(2, 0, 1))?.id)
    }

    @Test
    fun rejectsMalformedUtf8AndOversizedTcpHeader() {
        val invalid = buffer(20).position(18).put(1).put(0xff.toByte()).array()
        assertThrows(IllegalArgumentException::class.java) {
            Frame(Type.HELLO, 0, 0, 1, 0, invalid).encode()
        }
        val header = buffer(28).putInt(16, Int.MAX_VALUE).array()
        assertThrows(IllegalArgumentException::class.java) {
            Frame.read(java.io.DataInputStream(header.inputStream()))
        }
    }
}
