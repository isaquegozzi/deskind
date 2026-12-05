package com.deskink.android.input

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class StylusSurfaceMappingTest {
    @Test
    fun stretchAndFitMonitorUseFullTabletSurface() {
        val stretch = DisplayMappingState(
            sessionId = 1L,
            monitorIndex = 0,
            aspectMode = AspectRatioMode.STRETCH,
            alignment = AspectAlignment.CENTER,
            activeRegionWidthPx = 1920,
            activeRegionHeightPx = 1080,
            region = MonitorRegion.FULL,
        )
        val rectStretch = StylusSurfaceMapping.resolveActiveSurfaceRect(2560, 1600, stretch)
        assertEquals(ActiveSurfaceRect(0f, 0f, 2560f, 1600f), rectStretch)

        val fitMonitor = stretch.copy(aspectMode = AspectRatioMode.FIT_MONITOR)
        val rectMonitor = StylusSurfaceMapping.resolveActiveSurfaceRect(2560, 1600, fitMonitor)
        assertEquals(ActiveSurfaceRect(0f, 0f, 2560f, 1600f), rectMonitor)
    }

    @Test
    fun fitTabletLetterboxes16x10TabletFor16x9Monitor() {
        val mapping = DisplayMappingState(
            sessionId = 1L,
            monitorIndex = 0,
            aspectMode = AspectRatioMode.FIT_TABLET,
            alignment = AspectAlignment.CENTER,
            activeRegionWidthPx = 1920,
            activeRegionHeightPx = 1080,
            region = MonitorRegion.FULL,
        )
        val centered = StylusSurfaceMapping.resolveActiveSurfaceRect(2560, 1600, mapping)
        assertEquals(0f, centered.left, 0.01f)
        assertEquals(80f, centered.top, 0.01f)
        assertEquals(2560f, centered.width, 0.01f)
        assertEquals(1440f, centered.height, 0.01f)

        val topAligned = StylusSurfaceMapping.resolveActiveSurfaceRect(
            2560,
            1600,
            mapping.copy(alignment = AspectAlignment.START),
        )
        assertEquals(0f, topAligned.top, 0.01f)
        assertEquals(1440f, topAligned.height, 0.01f)

        val bottomAligned = StylusSurfaceMapping.resolveActiveSurfaceRect(
            2560,
            1600,
            mapping.copy(alignment = AspectAlignment.END),
        )
        assertEquals(160f, bottomAligned.top, 0.01f)
        assertEquals(1440f, bottomAligned.height, 0.01f)
    }

    @Test
    fun fitTabletPillarboxes16x10TabletForVerticalMonitor() {
        val mapping = DisplayMappingState(
            sessionId = 1L,
            monitorIndex = 1,
            aspectMode = AspectRatioMode.FIT_TABLET,
            alignment = AspectAlignment.CENTER,
            activeRegionWidthPx = 1080,
            activeRegionHeightPx = 1920,
            region = MonitorRegion.FULL,
        )
        val centered = StylusSurfaceMapping.resolveActiveSurfaceRect(2560, 1600, mapping)
        assertEquals(900f, centered.width, 0.01f)
        assertEquals(1600f, centered.height, 0.01f)
        assertEquals(830f, centered.left, 0.01f)
        assertEquals(0f, centered.top, 0.01f)
    }

    @Test
    fun coordinateNormalizationClampsToActiveRect() {
        assertEquals(0, StylusSurfaceMapping.normalizeCoordinateInRect(50f, 80f, 1440f))
        assertEquals(0, StylusSurfaceMapping.normalizeCoordinateInRect(80f, 80f, 1440f))
        assertEquals(65535, StylusSurfaceMapping.normalizeCoordinateInRect(1519f, 80f, 1440f))
        assertEquals(65535, StylusSurfaceMapping.normalizeCoordinateInRect(1600f, 80f, 1440f))
        assertEquals(32768, StylusSurfaceMapping.normalizeCoordinateInRect(799.5f, 80f, 1440f))
    }

    @Test
    fun monitorRegionValidationAndAspectLabelsWork() {
        assertTrue(MonitorRegion.FULL.isValid())
        assertTrue(MonitorRegion.LEFT_HALF.isValid())
        assertFalse(MonitorRegion(6_000, 0, 5_000, 10_000).isValid())
        assertFalse(MonitorRegion(0, 0, 400, 10_000).isValid())

        assertEquals("16:9", StylusSurfaceMapping.formatAspectLabel(1920, 1080))
        assertEquals("16:10", StylusSurfaceMapping.formatAspectLabel(2560, 1600))
        assertEquals("21:9", StylusSurfaceMapping.formatAspectLabel(2560, 1080))
        assertEquals("21:9", StylusSurfaceMapping.formatAspectLabel(3440, 1440))
        assertEquals("9:16", StylusSurfaceMapping.formatAspectLabel(1080, 1920))
    }
}
