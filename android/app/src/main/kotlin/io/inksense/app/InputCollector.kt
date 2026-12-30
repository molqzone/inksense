package io.inksense.app

import android.os.SystemClock
import android.view.MotionEvent
import io.inksense.protocol.Type
import io.inksense.protocol.buffer
import kotlin.math.atan2
import kotlin.math.cos
import kotlin.math.hypot
import kotlin.math.sin

internal class InputCollector(
    private val session: Session,
    private val feedback: FeedbackView,
    private val drawing: (Boolean) -> Unit,
) {
    var policy: Int = 0
        set(value) {
            if (field != value) cancelTouch()
            field = value
        }
    private var contact = false
    private var hovering = false
    private var coolUntil = 0L
    private var batch = 0
    private var penX = 0f
    private var penY = 0f
    private var span = 0f
    private val touches = linkedMapOf<Int, Finger>()

    private data class Finger(
        val x: Float,
        val y: Float,
        val radius: Float,
    )

    fun reset() {
        cancelTouch()
        if (contact || hovering) leave()
    }

    private fun leave() {
        val data =
            buffer(34)
                .putShort(1)
                .put(4)
                .put(0)
                .putInt(++batch)
                .putShort(0)
        data.putFloat(penX).putFloat(penY)
        session.send(Type.PEN_BATCH, data.array())
        hovering = false
        contact = false
        coolUntil = SystemClock.uptimeMillis() + 150
        drawing(false)
        feedback.leave()
    }

    fun handle(
        event: MotionEvent,
        width: Int,
        height: Int,
    ): Boolean {
        if (width == 0 || height == 0) return false
        if (event.actionMasked == MotionEvent.ACTION_CANCEL) {
            reset()
            return true
        }
        val pen =
            (0 until event.pointerCount).firstOrNull {
                event.getToolType(it) == MotionEvent.TOOL_TYPE_STYLUS ||
                    event.getToolType(it) == MotionEvent.TOOL_TYPE_ERASER
            }
        if (pen != null) {
            cancelTouch()
            stylus(event, pen, width, height)
        } else if (!contact && !hovering && event.eventTime >= coolUntil && policy != 2) {
            fingers(event, width, height)
        }
        return true
    }

    private fun stylus(
        e: MotionEvent,
        p: Int,
        w: Int,
        h: Int,
    ) {
        if (e.actionMasked == MotionEvent.ACTION_HOVER_EXIT) return leave()
        val action =
            when (e.actionMasked) {
                MotionEvent.ACTION_HOVER_ENTER, MotionEvent.ACTION_HOVER_MOVE -> 3
                MotionEvent.ACTION_POINTER_DOWN, MotionEvent.ACTION_DOWN -> 1
                MotionEvent.ACTION_POINTER_UP, MotionEvent.ACTION_UP -> 2
                MotionEvent.ACTION_MOVE -> if (contact) 0 else 3
                else -> return
            }
        if (action in 1..2 && e.actionIndex != p) return
        val x = e.getX(p)
        val y = e.getY(p)
        if (x !in 0f..w.toFloat() || y !in 0f..h.toFloat()) {
            if (contact || hovering) leave()
            return
        }
        contact = action == 0 || action == 1
        hovering = action == 3
        coolUntil = SystemClock.uptimeMillis() + 150
        drawing(contact)
        feedback.sample(x, y, contact)
        var flags = if (e.isButtonPressed(MotionEvent.BUTTON_STYLUS_PRIMARY)) 1 else 0
        if (e.getToolType(p) == MotionEvent.TOOL_TYPE_ERASER) flags = flags or 2
        samples(e, p, w, h, action, flags)
    }

    private fun samples(e: MotionEvent, p: Int, w: Int, h: Int, action: Int, flags: Int) {
        // Each historical point gets a positive offset relative to the oldest
        // event in its batch, not the time at which Android dispatched it.
        val epoch = nowUs() - SystemClock.uptimeMillis() * 1000
        val last = e.historySize
        var first = 0
        while (first <= last) {
            val end = minOf(last, first + 47)
            val base = if (first == last) e.eventTime else e.getHistoricalEventTime(first)
            val kind =
                when {
                    action == 2 && end != last -> 0
                    action == 1 && first > 0 -> 0
                    else -> action
                }
            val bytes =
                buffer(10 + (end - first + 1) * 24)
                    .putShort((end - first + 1).toShort())
                    .put(kind.toByte())
                    .put(flags.toByte())
                    .putInt(++batch)
                    .putShort(0)
            for (i in first..end) {
                fun axis(code: Int): Float {
                    val value = if (i == last) e.getAxisValue(code, p) else e.getHistoricalAxisValue(code, p, i)
                    return if (value.isFinite()) value else 0f
                }
                val time = if (i == last) e.eventTime else e.getHistoricalEventTime(i)
                penX = (axis(MotionEvent.AXIS_X) / w).coerceIn(0f, 1f)
                penY = (axis(MotionEvent.AXIS_Y) / h).coerceIn(0f, 1f)
                val tilt = axis(MotionEvent.AXIS_TILT).coerceIn(0f, 1.5707963f)
                val direction = axis(MotionEvent.AXIS_ORIENTATION)
                val pressure = if (hovering || action == 2 && i == last) 0f else axis(MotionEvent.AXIS_PRESSURE)
                bytes
                    .putFloat(penX)
                    .putFloat(penY)
                    .putFloat(pressure.coerceIn(0f, 1f))
                    .putFloat(atan2(sin(tilt) * sin(direction), cos(tilt)))
                    .putFloat(atan2(-sin(tilt) * cos(direction), cos(tilt)))
                    .putInt(((time - base) * 1000).toInt())
            }
            session.send(Type.PEN_BATCH, bytes.array(), kind == 1 || kind == 2, epoch + base * 1000)
            first = end + 1
        }
    }

    private fun fingers(
        e: MotionEvent,
        w: Int,
        h: Int,
    ) {
        val action =
            when (e.actionMasked) {
                MotionEvent.ACTION_DOWN, MotionEvent.ACTION_POINTER_DOWN -> 1
                MotionEvent.ACTION_UP, MotionEvent.ACTION_POINTER_UP -> 2
                MotionEvent.ACTION_MOVE -> 0
                else -> return
            }
        val changed = e.getPointerId(e.actionIndex)
        val maxSize = feedback.resources.displayMetrics.density * 50f
        if (e.pointerCount > 10) return cancelTouch()
        for (i in 0 until e.pointerCount) {
            val id = e.getPointerId(i)
            val major = e.getTouchMajor(i)
            val x = e.getX(i) / w
            val y = e.getY(i) / h
            if (e.getToolType(i) != MotionEvent.TOOL_TYPE_FINGER ||
                major !in 0f..maxSize ||
                x !in 0f..1f ||
                y !in 0f..1f
            ) {
                return cancelTouch()
            }
            if (id in touches || id == changed && action == 1) {
                touches[id] = Finger(x, y, (major / (2 * minOf(w, h))).coerceIn(0f, 1f))
            }
        }
        if (policy == 0 && changed in touches) sendTouch(changed, action)
        if (action == 2) touches.remove(changed)
        zoom(w, h, maxSize)
    }

    private fun zoom(w: Int, h: Int, maxSize: Float) {
        if (policy == 1 && touches.size == 2) {
            val (a, b) = touches.values.toList()
            val current = hypot((a.x - b.x) * w, (a.y - b.y) * h)
            if (span == 0f || kotlin.math.abs(current - span) > maxSize * 0.35f) {
                if (span != 0f) session.key(14, 3, if (current > span) 1 else -1)
                span = current
            }
        } else {
            span = 0f
        }
    }

    private fun cancelTouch() {
        if (touches.isNotEmpty() && policy == 0) sendTouch(-1, 3)
        touches.clear()
        span = 0f
    }

    private fun sendTouch(
        changed: Int,
        action: Int,
    ) {
        val data =
            buffer(4 + touches.size * 16)
                .put(touches.size.toByte())
                .put(if (action == 3) 1 else 0)
                .putShort(0)
        for ((id, finger) in touches) {
            val kind = if (id == changed || action == 3) action else 0
            data
                .putShort(id.toShort())
                .put(kind.toByte())
                .put(0)
                .putFloat(finger.x)
                .putFloat(finger.y)
                .putFloat(finger.radius)
        }
        session.send(Type.TOUCH_FRAME, data.array(), action != 0)
    }
}
