package com.deskink.android.input

import kotlin.math.abs
import kotlin.math.roundToInt

object AspectRatioMode {
    const val STRETCH = 0
    const val FIT_TABLET = 1
    const val FIT_MONITOR = 2
}

object AspectAlignment {
    const val CENTER = 0
    const val START = 1
    const val END = 2
}

data class MonitorRegion(
    val leftBps: Int,
    val topBps: Int,
    val widthBps: Int,
    val heightBps: Int,
) {
    fun isValid(): Boolean =
        leftBps in 0..FULL_SCALE_BPS &&
            topBps in 0..FULL_SCALE_BPS &&
            widthBps in MINIMUM_EXTENT_BPS..FULL_SCALE_BPS &&
            heightBps in MINIMUM_EXTENT_BPS..FULL_SCALE_BPS &&
            leftBps + widthBps <= FULL_SCALE_BPS &&
            topBps + heightBps <= FULL_SCALE_BPS

    companion object {
        const val FULL_SCALE_BPS = 10_000
        const val MINIMUM_EXTENT_BPS = 500

        val FULL = MonitorRegion(0, 0, FULL_SCALE_BPS, FULL_SCALE_BPS)
        val LEFT_HALF = MonitorRegion(0, 0, 5_000, FULL_SCALE_BPS)
        val RIGHT_HALF = MonitorRegion(5_000, 0, 5_000, FULL_SCALE_BPS)
        val CENTER_80 = MonitorRegion(1_000, 1_000, 8_000, 8_000)
    }
}

data class DisplayMappingState(
    val sessionId: Long,
    val monitorIndex: Int,
    val aspectMode: Int,
    val alignment: Int,
    val activeRegionWidthPx: Int,
    val activeRegionHeightPx: Int,
    val region: MonitorRegion,
)

data class ActiveSurfaceRect(
    val left: Float,
    val top: Float,
    val width: Float,
    val height: Float,
) {
    val right: Float get() = left + width
    val bottom: Float get() = top + height
}

object StylusSurfaceMapping {
    private const val RATIO_EPSILON = 1e-4
    private const val USHORT_MAX = 0xffff

    fun resolveActiveSurfaceRect(
        surfaceWidth: Int,
        surfaceHeight: Int,
        mapping: DisplayMappingState?,
    ): ActiveSurfaceRect {
        if (surfaceWidth <= 0 || surfaceHeight <= 0) {
            return ActiveSurfaceRect(0f, 0f, 0f, 0f)
        }
        val full = ActiveSurfaceRect(0f, 0f, surfaceWidth.toFloat(), surfaceHeight.toFloat())
        if (mapping == null ||
            mapping.aspectMode != AspectRatioMode.FIT_TABLET ||
            mapping.activeRegionWidthPx <= 0 ||
            mapping.activeRegionHeightPx <= 0
        ) {
            return full
        }

        val targetRatio = mapping.activeRegionWidthPx.toDouble() / mapping.activeRegionHeightPx.toDouble()
        val tabletRatio = surfaceWidth.toDouble() / surfaceHeight.toDouble()
        if (abs(tabletRatio - targetRatio) < RATIO_EPSILON) return full

        return if (tabletRatio < targetRatio) {
            val normHeight = (tabletRatio / targetRatio).coerceIn(0.05, 1.0)
            val normTop = alignNormalized(1.0 - normHeight, mapping.alignment)
            ActiveSurfaceRect(
                left = 0f,
                top = (normTop * surfaceHeight).toFloat(),
                width = surfaceWidth.toFloat(),
                height = (normHeight * surfaceHeight).toFloat(),
            )
        } else {
            val normWidth = (targetRatio / tabletRatio).coerceIn(0.05, 1.0)
            val normLeft = alignNormalized(1.0 - normWidth, mapping.alignment)
            ActiveSurfaceRect(
                left = (normLeft * surfaceWidth).toFloat(),
                top = 0f,
                width = (normWidth * surfaceWidth).toFloat(),
                height = surfaceHeight.toFloat(),
            )
        }
    }

    fun normalizeCoordinateInRect(value: Float, origin: Float, extent: Float): Int {
        if (!value.isFinite() || !origin.isFinite() || !extent.isFinite() || extent <= 1f) return 0
        val normalized = ((value - origin) / (extent - 1f)).coerceIn(0f, 1f)
        return (normalized * USHORT_MAX).roundToInt()
    }

    fun formatAspectLabel(width: Int, height: Int): String {
        if (width <= 0 || height <= 0) return ""
        val ratio = width.toDouble() / height.toDouble()
        val known = listOf(
            Triple("16:9", 16.0 / 9.0, 0.03),
            Triple("16:10", 16.0 / 10.0, 0.03),
            Triple("21:9", 21.0 / 9.0, 0.07),
            Triple("32:9", 32.0 / 9.0, 0.07),
            Triple("4:3", 4.0 / 3.0, 0.03),
            Triple("3:2", 3.0 / 2.0, 0.03),
            Triple("9:16", 9.0 / 16.0, 0.03),
            Triple("10:16", 10.0 / 16.0, 0.03),
            Triple("1:1", 1.0, 0.03),
        )
        known.firstOrNull { (_, target, tolerance) -> abs(ratio - target) < tolerance }
            ?.let { return it.first }
        val divisor = gcd(width, height)
        val rw = width / divisor
        val rh = height / divisor
        return if (rw <= 32 && rh <= 32) "$rw:$rh" else String.format(java.util.Locale.US, "%.2f:1", ratio)
    }

    private fun alignNormalized(slack: Double, alignment: Int): Double = when (alignment) {
        AspectAlignment.START -> 0.0
        AspectAlignment.END -> slack.coerceAtLeast(0.0)
        else -> slack.coerceAtLeast(0.0) * 0.5
    }

    private fun gcd(a: Int, b: Int): Int {
        var x = a
        var y = b
        while (y != 0) {
            val t = x % y
            x = y
            y = t
        }
        return x.coerceAtLeast(1)
    }
}
