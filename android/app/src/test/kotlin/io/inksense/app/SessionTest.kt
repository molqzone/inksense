package io.inksense.app

import io.inksense.protocol.ACK_REQUIRED
import io.inksense.protocol.Frame
import io.inksense.protocol.RETRANSMIT
import io.inksense.protocol.Type
import io.inksense.protocol.buffer
import io.inksense.protocol.reader
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Test
import java.io.DataInputStream
import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.ServerSocket

class SessionTest {
    private val local = InetAddress.getByName("127.0.0.1")
    private val tablet = { Tablet("InkSense test", listOf("video/avc")) }
    private val sessionId = 0x1234abcd

    private fun welcome(port: Int): ByteArray {
        val body = buffer(24).putInt(0).putInt(sessionId)
            .putShort(1600).putShort(1000).putShort(60).putShort(port.toShort())
            .putInt(13).putInt(800)
        return Frame(Type.HELLO_ACK, 0, sessionId, 1, 123, body.array()).encode()
    }

    private fun video(): ByteArray {
        val body = buffer(23).putInt(1).putShort(0).putShort(1)
            .put(10).put(2).putShort(1600).putShort(1000).putInt(0).putShort(0)
            .put(byteArrayOf(7, 8, 9))
        return Frame(Type.VIDEO_CHUNK, 0, sessionId, 2, 123, body.array()).encode()
    }

    private suspend fun exercise(client: Session, peer: suspend () -> Unit) = coroutineScope {
        val running = async(Dispatchers.IO) {
            try {
                client.run(2800, 1840, 120, 0) { assertEquals(sessionId, it) }
            } catch (_: IOException) {
                // Disconnect closes any blocked control and media reads.
            }
        }
        try {
            withTimeout(5000) { peer() }
        } finally {
            client.close()
            running.await()
        }
    }

    @Test
    fun twoTcpChannelsAndBye() = runBlocking {
        ServerSocket(0, 1, local).use { control ->
            ServerSocket(0, 1, local).use { video ->
                control.soTimeout = 3000
                video.soTimeout = 3000
                val client = Session(Host.USB, control.localPort, video.localPort, tablet)
                exercise(client) {
                    control.accept().use { socket ->
                        socket.soTimeout = 3000
                        val input = DataInputStream(socket.getInputStream())
                        assertEquals(Type.HELLO, Frame.read(input).type)
                        socket.getOutputStream().write(welcome(video.localPort))
                        video.accept().use { media ->
                            media.soTimeout = 3000
                            val id = DataInputStream(media.getInputStream()).readInt()
                            assertEquals(sessionId, Integer.reverseBytes(id))
                            media.getOutputStream().write(video())
                            assertArrayEquals(byteArrayOf(7, 8, 9), client.video.receive().bytes)
                            for (request in 1..3) {
                                client.display(request.toByte(), true)
                                var next = Frame.read(input)
                                while (next.type == Type.PING) next = Frame.read(input)
                                assertEquals(Type.DISPLAY_REQ, next.type)
                                assertArrayEquals(byteArrayOf(request.toByte(), 1, 0, 0), next.payload)
                            }
                            client.disconnect()
                            while (Frame.read(input).type != Type.BYE) Unit
                        }
                    }
                }
            }
        }
    }

    @Test
    fun udpRetransmitsLostKeyAndReceivesVideoOnSameSocket() = runBlocking {
        DatagramSocket(0, local).use { control ->
            DatagramSocket(0, local).use { video ->
                control.soTimeout = 3000
                val client = Session(Host("test", "127.0.0.1"), control.localPort, video.localPort, tablet)
                val datagram = DatagramPacket(ByteArray(2048), 2048)
                fun receive(type: Type): Frame {
                    while (true) {
                        datagram.length = datagram.data.size
                        control.receive(datagram)
                        val frame = Frame.decode(datagram.data.copyOf(datagram.length))
                        if (frame.type == type) return frame
                    }
                }

                fun DatagramSocket.reply(bytes: ByteArray) = send(DatagramPacket(bytes, bytes.size, datagram.socketAddress))

                exercise(client) {
                    assertEquals(ACK_REQUIRED, receive(Type.HELLO).flags)
                    control.reply(welcome(video.localPort))
                    receive(Type.PING)
                    video.reply(video())
                    assertArrayEquals(byteArrayOf(7, 8, 9), client.video.receive().bytes)
                    client.key(14, 3, -2)
                    val first = receive(Type.KEY_EVENT)
                    val next = receive(Type.KEY_EVENT)
                    assertEquals(first.seq, next.seq)
                    assertEquals(-2, first.payload.reader().getInt(4))
                    assertEquals(ACK_REQUIRED or RETRANSMIT, next.flags)
                    control.reply(Frame(Type.ACK, 0, sessionId, 3, 124, buffer(8).putInt(next.seq).array()).encode())
                    client.disconnect()
                    receive(Type.BYE)
                }
            }
        }
    }
}
