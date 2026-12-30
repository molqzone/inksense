#pragma once

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

/* All calls use the C calling convention (cdecl). All byte buffers and
 * output arguments are caller-owned. Never share a handle concurrently. */

/* Zero for a complete and valid ISKP v1 packet. */
int32_t isk_validate(const uint8_t *data, uint32_t len);

typedef struct IskPen IskPen;
typedef struct IskPenResult {
    int32_t x, y;          /* Physical desktop pixels. */
    int32_t hi_x, hi_y;    /* HIMETRIC before pixel rounding. */
    float pressure;
} IskPenResult;

IskPen *isk_pen_new(void);
void isk_pen_free(IskPen *pen);
void isk_pen_reset(IskPen *pen);

/* x, y, pressure and the three monotone curve controls are normalized.
 * smoothing: 0 off, 1 light, 2 medium. dpi: 96 at 100% Windows scaling.
 * Returns zero on success. Invalid input leaves the result unchanged. */
int32_t isk_pen_process(IskPen *pen, float x, float y, float pressure,
                        uint64_t timestamp_us, float y25, float y50, float y75,
                        uint32_t smoothing, int32_t left, int32_t top,
                        uint32_t width, uint32_t height, float dpi,
                        IskPenResult *out);

#ifdef _WIN32
typedef struct IskVideo IskVideo;

/* Use one dedicated MTA thread from open through close.
 * The display is selected by its physical desktop origin. Width and height
 * are even output dimensions. Codec 1 = H.264, 2 = HEVC. Null on failure. */
IskVideo *isk_video_open(int32_t left, int32_t top, uint32_t width,
                         uint32_t height, uint32_t fps, uint32_t bitrate_bps,
                         uint32_t codec, uint32_t *hdr_out);

/* Returns Annex B byte count (positive), 0 when idle, -1 on capture/encode
 * error or -2 for insufficient capacity. Bit 0 of flags_out means keyframe
 * with inline parameter sets. IDR requests are latched until next input. */
int32_t isk_video_next(IskVideo *video, uint32_t request_idr, uint8_t *buffer,
                       uint32_t capacity, uint32_t *flags_out);
int32_t isk_video_error(void); /* Last video failure HRESULT on this thread. */
void isk_video_close(IskVideo *video);
#endif

#ifdef __cplusplus
}
#endif
