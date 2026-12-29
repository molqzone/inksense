package io.inksense.app

import android.content.Context
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.Rect
import android.media.MediaCodec
import android.media.MediaFormat
import android.os.Build
import android.os.SystemClock
import android.view.MotionEvent
import android.view.Surface
import android.view.SurfaceHolder
import android.view.SurfaceView
import android.view.View
import android.widget.FrameLayout
import io.inksense.protocol.VideoFrame
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeoutOrNull
import timber.log.Timber

// The AndroidView itself has the negotiated stream aspect ratio. Black bars
// belong to the parent and therefore cannot receive pointer events here.
class CanvasView(
    context: Context,
    private val session: Session,
    drawing: (Boolean) -> Unit,
) : FrameLayout(context),
    SurfaceHolder.Callback {
    private val overlay = FeedbackView(context)
    private val input = InputCollector(session, overlay, drawing)
    private var job: Job? = null
    private val decoder = SurfaceView(context)

    init {
        addView(decoder)
        addView(overlay)
        decoder.holder.addCallback(this)
        isFocusable = true
        keepScreenOn = true
    }

    fun options(
        policy: Int,
        cursor: Boolean,
        predict: Boolean,
    ) {
        input.policy = policy
        overlay.cursor = cursor
        overlay.predict = predict
    }

    override fun surfaceCreated(holder: SurfaceHolder) {
        val previous = job
        job =
            CoroutineScope(Dispatchers.Default).launch {
                previous?.join()
                session.requestIdr()
                val player = Player(holder.surface)
                try {
                    while (isActive) {
                        try {
                            val received = withTimeoutOrNull(10) { session.video.receiveCatching() }
                            if (received?.isClosed == true) break
                            val frame = received?.getOrNull()
                            if (frame != null && frame.codec == 10) {
                                decodeStill(frame)?.let { bitmap -> post { overlay.still = bitmap } }
                            } else {
                                if (frame != null) player.submit(frame)
                                if (player.drain()) post { overlay.still = null }
                            }
                        } catch (e: IllegalStateException) {
                            Timber.w(e, "Decoder reset")
                            player.close()
                            session.requestIdr()
                        } catch (e: java.io.IOException) {
                            Timber.w(e, "Codec unavailable")
                            player.close()
                            session.requestIdr()
                        } catch (e: IllegalArgumentException) {
                            Timber.w(e, "Unsupported stream format")
                            player.close()
                            session.requestIdr()
                        }
                    }
                } finally {
                    player.close()
                }
            }
    }

    private fun decodeStill(frame: VideoFrame): Bitmap? {
        val options = BitmapFactory.Options().apply { inJustDecodeBounds = true }
        BitmapFactory.decodeByteArray(frame.bytes, 0, frame.bytes.size, options)
        if (options.outWidth != frame.width || options.outHeight != frame.height) return null
        return BitmapFactory.decodeByteArray(frame.bytes, 0, frame.bytes.size)
    }

    override fun surfaceChanged(
        holder: SurfaceHolder,
        format: Int,
        width: Int,
        height: Int,
    ) {
        if (Build.VERSION.SDK_INT >= 30) {
            val fps =
                session.stream.value
                    ?.fps
                    ?.toFloat() ?: 60f
            holder.surface.setFrameRate(fps.coerceIn(1f, 240f), Surface.FRAME_RATE_COMPATIBILITY_DEFAULT)
        }
    }

    override fun surfaceDestroyed(holder: SurfaceHolder) {
        job?.cancel()
        input.reset()
    }

    override fun onTouchEvent(event: MotionEvent): Boolean = input.handle(event, width, height)

    override fun onHoverEvent(event: MotionEvent): Boolean = input.handle(event, width, height)
}

private class Player(
    private val surface: Surface,
) {
    private var codec: MediaCodec? = null
    private var config: Triple<Int, Int, Int>? = null
    private val info = MediaCodec.BufferInfo()

    fun submit(frame: VideoFrame) {
        val requested = Triple(frame.codec, frame.width, frame.height)
        if (config != requested) {
            close()
            if (!frame.keyFrame && frame.flags and 4 == 0) return
            val mime = if (frame.codec == 1) MediaFormat.MIMETYPE_VIDEO_AVC else MediaFormat.MIMETYPE_VIDEO_HEVC
            val format = MediaFormat.createVideoFormat(mime, frame.width, frame.height)
            format.setInteger(MediaFormat.KEY_MAX_INPUT_SIZE, maxOf(frame.width * frame.height, frame.bytes.size))
            if (Build.VERSION.SDK_INT >= 30) format.setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
            val next = MediaCodec.createDecoderByType(mime)
            codec = next
            next.configure(format, surface, null, 0)
            next.start()
            config = requested
        }
        val decoder = checkNotNull(codec)
        val index = decoder.dequeueInputBuffer(12000)
        check(index >= 0)
        val target = checkNotNull(decoder.getInputBuffer(index))
        target.clear()
        check(target.remaining() >= frame.bytes.size)
        target.put(frame.bytes)
        val flags =
            when {
                frame.keyFrame -> MediaCodec.BUFFER_FLAG_KEY_FRAME
                frame.flags and 4 != 0 -> MediaCodec.BUFFER_FLAG_CODEC_CONFIG
                else -> 0
            }
        decoder.queueInputBuffer(index, 0, frame.bytes.size, nowUs(), flags)
    }

    fun drain(): Boolean {
        val decoder = codec ?: return false
        var rendered = false
        while (true) {
            val index = decoder.dequeueOutputBuffer(info, 0)
            if (index == MediaCodec.INFO_TRY_AGAIN_LATER) return rendered
            if (index >= 0) {
                decoder.releaseOutputBuffer(index, true)
                rendered = true
            }
        }
    }

    fun close() {
        runCatching { codec?.release() }
        codec = null
        config = null
    }
}

internal class FeedbackView(
    context: Context,
) : View(context) {
    var cursor = true
    var predict = false
    var still: Bitmap? = null
        set(value) {
            if (field !== value) {
                field = value
                postInvalidateOnAnimation()
            }
        }
    private val pen =
        Paint(Paint.ANTI_ALIAS_FLAG).apply {
            color = Color.WHITE
            style = Paint.Style.STROKE
            strokeWidth = resources.displayMetrics.density
        }
    private val source = Rect()
    private val trail = ArrayDeque<Dot>()
    private var tip: Dot? = null

    private data class Dot(
        val x: Float,
        val y: Float,
        val ms: Long,
    )

    fun sample(
        x: Float,
        y: Float,
        contact: Boolean,
    ) {
        val point = Dot(x, y, SystemClock.uptimeMillis())
        tip = point
        if (predict && contact) trail.addLast(point) else trail.clear()
        postInvalidateOnAnimation()
    }

    fun leave() {
        tip = null
        trail.clear()
        postInvalidateOnAnimation()
    }

    override fun onDraw(canvas: Canvas) {
        still?.let {
            source.set(0, 0, width, height)
            canvas.drawBitmap(it, null, source, null)
        }
        val now = SystemClock.uptimeMillis()
        while (trail.isNotEmpty() && now - trail.first().ms >= 30) trail.removeFirst()
        if (trail.isNotEmpty()) {
            pen.color = Color.WHITE
            for (i in 1 until trail.size) {
                val a = trail[i - 1]
                val b = trail[i]
                pen.alpha = ((30 - (now - a.ms)) * 2).toInt()
                canvas.drawLine(a.x, a.y, b.x, b.y, pen)
            }
            postInvalidateOnAnimation()
        }
        val point = tip ?: return
        if (cursor) {
            pen.color = Color.BLACK
            canvas.drawCircle(point.x, point.y, pen.strokeWidth * 5, pen)
            pen.color = Color.WHITE
            canvas.drawCircle(point.x, point.y, pen.strokeWidth * 4, pen)
        }
    }
}
