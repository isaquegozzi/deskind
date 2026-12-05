package com.deskink.android.ui

import android.content.Context
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.Paint
import android.graphics.RectF
import android.view.MotionEvent
import android.view.View
import com.deskink.android.R
import com.deskink.android.input.AspectRatioMode
import com.deskink.android.input.DisplayMappingState
import com.deskink.android.input.StylusInputEngine
import com.deskink.android.input.StylusSurfaceMapping

class StylusCaptureView(
    context: Context,
    private val inputEngine: StylusInputEngine,
    private val eventObserver: ((MotionEvent, Int, Int) -> Unit)? = null,
    private val twoFingerTapObserver: (() -> Unit)? = null,
    private val unbufferedDispatchEnabled: (() -> Boolean)? = null,
    private val onSurfaceSizeChanged: ((Int, Int) -> Unit)? = null,
) : View(context) {
    private val density = resources.displayMetrics.density
    private val crosshairPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = context.getColor(R.color.deskink_accent)
        strokeWidth = 3f * density
        style = Paint.Style.STROKE
    }
    private val inactiveBarPaint = Paint().apply {
        color = Color.argb(110, 8, 10, 14)
        style = Paint.Style.FILL
    }
    private val activeBorderPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = context.getColor(R.color.deskink_accent)
        alpha = 150
        strokeWidth = 1.5f * density
        style = Paint.Style.STROKE
    }
    private val badgeTextPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        color = context.getColor(R.color.deskink_muted)
        textSize = 11f * density
        textAlign = Paint.Align.RIGHT
    }
    private val activeBorderRect = RectF()
    private val twoFingerTapDetector = TwoFingerTapDetector(
        maximumDurationMs = 350,
        maximumMovementPx = 28f * density,
    )
    private var displayMapping: DisplayMappingState? = null
    private var cachedAspectLabel: String = ""

    init {
        setBackgroundColor(context.getColor(R.color.deskink_surface))
        contentDescription = context.getString(R.string.capture_surface_description)
        isFocusable = true
        isClickable = true
    }

    fun updateDisplayMapping(mapping: DisplayMappingState?) {
        displayMapping = mapping
        cachedAspectLabel = if (mapping != null && mapping.aspectMode == AspectRatioMode.FIT_TABLET) {
            val ratio = StylusSurfaceMapping.formatAspectLabel(
                mapping.activeRegionWidthPx,
                mapping.activeRegionHeightPx,
            )
            if (ratio.isNotEmpty()) "Área proporcional • $ratio" else "Área proporcional"
        } else {
            ""
        }
        postInvalidateOnAnimation()
    }

    override fun onSizeChanged(w: Int, h: Int, oldw: Int, oldh: Int) {
        super.onSizeChanged(w, h, oldw, oldh)
        if (w > 0 && h > 0 && (w != oldw || h != oldh)) {
            onSurfaceSizeChanged?.invoke(w, h)
        }
    }

    override fun onTouchEvent(event: MotionEvent): Boolean {
        requestLowLatencyDispatch(event)
        observeTwoFingerTap(event)
        capture(event)
        if (event.actionMasked == MotionEvent.ACTION_UP) {
            performClick()
        }
        return true
    }

    override fun onHoverEvent(event: MotionEvent): Boolean {
        requestLowLatencyDispatch(event)
        capture(event)
        return true
    }

    override fun onGenericMotionEvent(event: MotionEvent): Boolean {
        return when (event.actionMasked) {
            MotionEvent.ACTION_BUTTON_PRESS,
            MotionEvent.ACTION_BUTTON_RELEASE,
            -> {
                capture(event)
                true
            }
            else -> super.onGenericMotionEvent(event)
        }
    }

    override fun performClick(): Boolean {
        super.performClick()
        return true
    }

    override fun onDraw(canvas: Canvas) {
        super.onDraw(canvas)
        drawActiveAspectGuides(canvas)
        if (!inputEngine.hasSamples()) {
            return
        }
        val x = inputEngine.lastX()
        val y = inputEngine.lastY()
        val radius = 12f * density
        canvas.drawCircle(x, y, radius, crosshairPaint)
        canvas.drawLine(x - radius * 1.5f, y, x + radius * 1.5f, y, crosshairPaint)
        canvas.drawLine(x, y - radius * 1.5f, x, y + radius * 1.5f, crosshairPaint)
    }

    private fun drawActiveAspectGuides(canvas: Canvas) {
        val mapping = displayMapping ?: return
        if (mapping.aspectMode != AspectRatioMode.FIT_TABLET || width <= 0 || height <= 0) return
        val active = StylusSurfaceMapping.resolveActiveSurfaceRect(width, height, mapping)
        val hasLetterbox = active.top > 1f || active.bottom < height - 1f
        val hasPillarbox = active.left > 1f || active.right < width - 1f
        if (!hasLetterbox && !hasPillarbox) return

        val w = width.toFloat()
        val h = height.toFloat()
        if (active.top > 0f) canvas.drawRect(0f, 0f, w, active.top, inactiveBarPaint)
        if (active.bottom < h) canvas.drawRect(0f, active.bottom, w, h, inactiveBarPaint)
        if (active.left > 0f) canvas.drawRect(0f, active.top, active.left, active.bottom, inactiveBarPaint)
        if (active.right < w) canvas.drawRect(active.right, active.top, w, active.bottom, inactiveBarPaint)

        val inset = activeBorderPaint.strokeWidth * 0.5f
        activeBorderRect.set(
            active.left + inset,
            active.top + inset,
            active.right - inset,
            active.bottom - inset,
        )
        canvas.drawRect(activeBorderRect, activeBorderPaint)

        if (cachedAspectLabel.isNotEmpty()) {
            canvas.drawText(
                cachedAspectLabel,
                active.right - 10f * density,
                active.bottom - 8f * density,
                badgeTextPaint,
            )
        }
    }

    private fun capture(event: MotionEvent) {
        inputEngine.consume(event)
        eventObserver?.invoke(event, width, height)
        postInvalidateOnAnimation()
    }

    private fun requestLowLatencyDispatch(event: MotionEvent) {
        if (unbufferedDispatchEnabled?.invoke() != true) return
        if (event.actionMasked == MotionEvent.ACTION_DOWN ||
            event.actionMasked == MotionEvent.ACTION_HOVER_ENTER) {
            requestUnbufferedDispatch(event)
        }
    }

    private fun observeTwoFingerTap(event: MotionEvent) {
        val bothPointersAreFingers = event.pointerCount == 2 &&
            event.getToolType(0) == MotionEvent.TOOL_TYPE_FINGER &&
            event.getToolType(1) == MotionEvent.TOOL_TYPE_FINGER
        when (event.actionMasked) {
            MotionEvent.ACTION_POINTER_DOWN -> {
                if (bothPointersAreFingers) {
                    twoFingerTapDetector.begin(event.eventTime, centroidX(event), centroidY(event))
                } else {
                    twoFingerTapDetector.cancel()
                }
            }
            MotionEvent.ACTION_MOVE -> {
                if (bothPointersAreFingers) {
                    twoFingerTapDetector.move(centroidX(event), centroidY(event))
                } else {
                    twoFingerTapDetector.cancel()
                }
            }
            MotionEvent.ACTION_POINTER_UP -> {
                if (bothPointersAreFingers && twoFingerTapDetector.end(
                        event.eventTime,
                        centroidX(event),
                        centroidY(event),
                    )) {
                    twoFingerTapObserver?.invoke()
                }
            }
            MotionEvent.ACTION_CANCEL, MotionEvent.ACTION_UP -> twoFingerTapDetector.cancel()
        }
    }

    private fun centroidX(event: MotionEvent) = (event.getX(0) + event.getX(1)) / 2f

    private fun centroidY(event: MotionEvent) = (event.getY(0) + event.getY(1)) / 2f
}
