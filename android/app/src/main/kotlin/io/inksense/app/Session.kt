package io.inksense.app

import android.media.MediaCodecList
import android.os.Build
import io.inksense.protocol.ACK_REQUIRED
import io.inksense.protocol.Frame
import io.inksense.protocol.Profile
import io.inksense.protocol.RETRANSMIT
import io.inksense.protocol.Type
import io.inksense.protocol.VideoAssembler
import io.inksense.protocol.VideoFrame
import io.inksense.protocol.buffer
import io.inksense.protocol.reader
import io.inksense.protocol.u16
import io.inksense.protocol.u8
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import java.io.DataInputStream
import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetSocketAddress
import java.net.Socket
import java.net.SocketTimeoutException
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicLong

data class Host(
    val name: String,
    val address: String,
    val usb: Boolean = false,
) {
    companion object {
        val USB = Host("USB", "127.0.0.1", true)
    }
}

data class Stream(
    val width: Int,
    val height: Int,
    val fps: Int,
    val extended: Boolean,
    val still: Boolean,
    val profile: Profile = Profile(0, 0, "InkSense", emptyList()),
    val rtt: Int = 0,
)

class Rejected(
    val status: Int,
) : IOException(
    when (status) {
        1, 2 -> "配对码无效，请重新输入"
        3 -> "电脑正在连接其他设备"
        else -> "宿主版本不兼容"
    },
)

fun nowUs(): Long = System.nanoTime() / 1000

data class Tablet(val model: String, val formats: Collection<String>) {
    companion object {
        fun detect() = Tablet(
            Build.MODEL,
            MediaCodecList(MediaCodecList.REGULAR_CODECS).codecInfos
                .filterNot { it.isEncoder }.flatMap { it.supportedTypes.asList() },
        )
    }
}

private data class Packet(
    val type: Type,
    val payload: ByteArray,
    val reliable: Boolean,
    val time: Long,
)

private class Retry(
    val frame: Frame,
    var due: Long,
    var attempt: Int = 0,
)

class Session(
    val host: Host,
    private val controlPort: Int = 19527,
    private val videoPort: Int = 19528,
    private val tablet: () -> Tablet = { Tablet.detect() },
) {
    val stream = MutableStateFlow<Stream?>(null)
    val video = Channel<VideoFrame>(6)
    private val out = Channel<Packet>(256)
    private val pending = ConcurrentHashMap<Int, Retry>()
    private var sessionId = 0
    private var seq = 1
    private val tcp = if (host.usb) Socket() else null
    private val media = if (host.usb) Socket() else null
    private var udp: DatagramSocket? = null
    private var remote: InetSocketAddress? = null
    private val rx = DatagramPacket(ByteArray(65536), 65536)
    private val lastResponse = AtomicLong()
    private val lastIdr = AtomicLong()
    private val assembler = VideoAssembler { requestIdr() }
    private var lastProfile: Int? = null
    private var lastDisplay: Int? = null

    fun send(
        type: Type,
        payload: ByteArray,
        reliable: Boolean = true,
        time: Long = nowUs(),
    ) {
        if (out.trySend(Packet(type, payload, reliable, time)).isFailure && reliable) close()
    }

    fun key(
        id: Int,
        action: Int,
        param: Int = 0,
    ) {
        send(
            Type.KEY_EVENT,
            buffer(8)
                .putShort(id.toShort())
                .put(action.toByte())
                .put(0)
                .putInt(param)
                .array(),
        )
    }

    fun requestIdr() {
        val now = nowUs()
        val last = lastIdr.get()
        if (now - last > 200_000 && lastIdr.compareAndSet(last, now)) {
            send(Type.VIDEO_FEEDBACK, buffer(12).putInt(1).array(), false)
        }
    }

    fun display(request: Byte, enabled: Boolean) {
        send(Type.DISPLAY_REQ, byteArrayOf(request, if (enabled) 1 else 0, 0, 0))
    }

    fun disconnect() = send(Type.BYE, byteArrayOf(0))

    fun close() {
        runCatching { tcp?.close() }
        runCatching { media?.close() }
        udp?.close()
        out.close()
        video.close()
    }

    suspend fun run(
        width: Int,
        height: Int,
        hz: Int,
        token: Long,
        onPaired: suspend (Int) -> Unit,
    ) {
        withContext(Dispatchers.IO) {
            try {
                val control = connect()
                val hello = Frame(Type.HELLO, if (host.usb) 0 else ACK_REQUIRED, 0, seq++, nowUs(), hello(width, height, hz, token))
                val ack = handshake(control, hello)
                val b = ack.payload.reader()
                val status = b.u8()
                if (status != 0) throw Rejected(status)
                b.u8()
                val extended = b.u8() == 1
                b.u8()
                sessionId = b.int
                val initial = Stream(b.u16(), b.u16(), b.u16(), extended, false)
                require(initial.width > 0 && initial.height > 0)
                require(b.u16() == videoPort && ack.session == sessionId)
                if (ack.flags and ACK_REQUIRED != 0) acknowledge(ack)
                onPaired(sessionId)
                stream.value = initial
                lastResponse.set(nowUs())
                if (host.usb) tcp!!.soTimeout = 4000 else udp!!.soTimeout = 1000
                exchange(control)
            } finally {
                close()
            }
        }
    }

    private fun connect(): DataInputStream? {
        val address = InetSocketAddress(host.address, controlPort)
        remote = address
        if (tcp != null) {
            tcp.connect(address, 1000)
            tcp.tcpNoDelay = true
            tcp.soTimeout = 3000
            return DataInputStream(tcp.getInputStream().buffered())
        }
        udp = DatagramSocket().apply { receiveBufferSize = 2 * 1024 * 1024 }
        return null
    }

    private fun hello(
        width: Int,
        height: Int,
        hz: Int,
        token: Long,
    ): ByteArray {
        val (name, types) = tablet()
        var caps = 8 or 16 or 32
        if ("video/hevc" in types) caps = caps or 1
        if ("video/avc" in types) caps = caps or 2
        if (host.usb) caps = caps or 128
        val model = name.take(16).encodeToByteArray()
        return buffer(19 + model.size)
            .putShort(width.toShort())
            .putShort(height.toShort())
            .putShort(hz.toShort())
            .putInt(caps)
            .putLong(token)
            .put(model.size.toByte())
            .put(model)
            .array()
    }

    private fun handshake(
        input: DataInputStream?,
        hello: Frame,
    ): Frame {
        if (input != null) {
            write(hello)
            return Frame.read(input).also { require(it.type == Type.HELLO_ACK) }
        }
        for ((index, wait) in listOf(20, 40, 80, 80, 1500).withIndex()) {
            write(if (index == 0) hello else hello.copy(flags = hello.flags or RETRANSMIT))
            val until = nowUs() + wait * 1000
            while (nowUs() < until) {
                udp!!.soTimeout = ((until - nowUs()) / 1000).toInt().coerceAtLeast(1)
                val frame =
                    try {
                        receive()
                    } catch (_: SocketTimeoutException) {
                        break
                    }
                if (frame?.type == Type.HELLO_ACK && rx.port == controlPort) return frame
            }
        }
        throw SocketTimeoutException()
    }

    private suspend fun exchange(input: DataInputStream?) = coroutineScope {
        val sender =
            launch {
                while (isActive) {
                    val packet = out.receive()
                    val flags = if (!host.usb && packet.reliable) ACK_REQUIRED else 0
                    val frame = Frame(packet.type, flags, sessionId, seq++, packet.time, packet.payload)
                    if (flags != 0) pending[frame.seq] = Retry(frame, nowUs() + 20_000)
                    write(frame)
                    if (packet.type == Type.BYE) {
                        if (!host.usb) {
                            repeat(25) { if (pending.containsKey(frame.seq)) delay(10) }
                        }
                        close()
                        return@launch
                    }
                }
            }
        val timer = launch { heartbeat() }
        val receiver =
            launch {
                if (input != null) {
                    while (isActive) handle(Frame.read(input), false)
                } else {
                    while (isActive) {
                        try {
                            val frame = receive() ?: continue
                            handle(frame, rx.port == videoPort)
                        } catch (_: SocketTimeoutException) {
                            // The heartbeat timer owns session expiry.
                        }
                    }
                }
            }
        val decoder =
            media?.let { socket ->
                launch {
                    socket.connect(InetSocketAddress(host.address, videoPort), 1500)
                    socket.getOutputStream().write(buffer(4).putInt(sessionId).array())
                    val wire = DataInputStream(socket.getInputStream().buffered(65536))
                    while (isActive) handle(Frame.read(wire), true)
                }
            }
        // A blocking read must be unblocked before structured concurrency can join it.
        try {
            sender.join()
        } finally {
            close()
            timer.cancel()
            receiver.cancel()
            decoder?.cancel()
        }
    }

    private suspend fun heartbeat() = coroutineScope {
        var nextPing = 0L
        while (isActive) {
            val now = nowUs()
            if (now - lastResponse.get() > 3_000_000) throw SocketTimeoutException()
            if (now >= nextPing) {
                send(Type.PING, buffer(8).putLong(now).array(), false)
                nextPing = now + 300_000
            }
            pending.forEach { (id, retry) ->
                if (now >= retry.due) {
                    if (retry.attempt++ >= 4) {
                        if (pending.remove(id) != null) throw SocketTimeoutException()
                    } else {
                        write(retry.frame.copy(flags = retry.frame.flags or RETRANSMIT))
                        retry.due = now + if (retry.attempt == 1) 40_000 else 80_000
                    }
                }
            }
            delay(if (host.usb) 100 else 5)
        }
    }

    private fun write(frame: Frame) {
        val bytes = frame.encode()
        if (tcp != null) {
            tcp.getOutputStream().write(bytes)
        } else {
            udp!!.send(DatagramPacket(bytes, bytes.size, remote!!))
        }
    }

    private fun receive(): Frame? {
        rx.length = rx.data.size
        udp!!.receive(rx)
        if (rx.address != remote!!.address || (rx.port != controlPort && rx.port != videoPort)) return null
        return try {
            Frame.decode(rx.data.copyOf(rx.length))
        } catch (_: IllegalArgumentException) {
            null
        }
    }

    private fun acknowledge(frame: Frame) {
        send(Type.ACK, buffer(8).putInt(frame.seq).array(), false)
    }

    private fun handle(
        frame: Frame,
        mediaChannel: Boolean,
    ) {
        if (frame.session != sessionId || mediaChannel != (frame.type == Type.VIDEO_CHUNK)) return
        if (mediaChannel) {
            val image = assembler.accept(frame.payload) ?: return
            if (video.trySend(image).isFailure) requestIdr()
            return
        }
        if (frame.flags and ACK_REQUIRED != 0) acknowledge(frame)
        lastResponse.set(nowUs())
        val b = frame.payload.reader()
        when (frame.type) {
            Type.ACK -> pending.remove(b.int)
            Type.PING -> send(Type.PONG, frame.payload, false)
            Type.PONG -> {
                val rtt = ((nowUs() - b.long) / 1000).toInt()
                stream.update { it?.copy(rtt = rtt) }
            }
            Type.BYE -> throw IOException("宿主已断开")
            Type.PROFILE_SYNC ->
                if (lastProfile?.let { frame.seq - it > 0 } != false) {
                    lastProfile = frame.seq
                    val profile = Profile.read(b)
                    stream.update { it?.copy(profile = profile) }
                }
            Type.DISPLAY_STATE ->
                if (lastDisplay?.let { frame.seq - it > 0 } != false) {
                    lastDisplay = frame.seq
                    val extended = b.u8() == 1
                    b.u16()
                    val still = b.u8() and 2 != 0
                    val width = b.u16()
                    val height = b.u16()
                    val fps = b.u16()
                    stream.update { it?.copy(width = width, height = height, fps = fps, extended = extended, still = still) }
                }
            else -> Unit
        }
    }
}
