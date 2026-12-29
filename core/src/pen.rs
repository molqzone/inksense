//! Stateful pen signal processing. Each stylus owns a single filter.
use std::f64::consts::TAU;

#[derive(Clone, Copy, Debug, Default)]
pub struct Pen {
    previous: Option<Sample>,
}

#[derive(Clone, Copy, Debug)]
struct Sample {
    time_us: u64,
    raw: [f64; 2],
    filtered: [f64; 2],
    velocity: [f64; 2],
}

#[repr(C)]
#[derive(Clone, Copy, Debug)]
pub struct PenResult {
    pub x: i32,
    pub y: i32,
    pub hi_x: i32,
    pub hi_y: i32,
    pub pressure: f32,
}

/// Monotone cubic Hermite interpolation through five uniformly spaced points.
/// Adjacent secants' harmonic mean gives zero slope at flat segments.
pub fn response(p: f32, control: [f32; 3]) -> Option<f32> {
    let y = [0.0, control[0], control[1], control[2], 1.0];
    if !(0.0..=1.0).contains(&p) || !y.windows(2).all(|pair| pair[0] <= pair[1]) {
        return None;
    }
    let slope = |i| match i {
        0 => y[1] - y[0],
        4 => y[4] - y[3],
        _ => {
            let left = y[i] - y[i - 1];
            let right = y[i + 1] - y[i];
            if left + right == 0.0 {
                0.0
            } else {
                2.0 * left * right / (left + right)
            }
        }
    };
    let x = 4.0 * p;
    let i = (x as usize).min(3);
    let t = x - i as f32;
    let result = y[i]
        + (y[i + 1] - y[i]) * t * t * (3.0 - 2.0 * t)
        + t * (1.0 - t) * ((1.0 - t) * slope(i) - t * slope(i + 1));
    Some(result.clamp(y[i], y[i + 1]))
}

fn alpha(hz: f64, dt: f64) -> f64 {
    1.0 / (1.0 + 1.0 / (TAU * hz * dt))
}

impl Pen {
    // One-Euro filter with a common speed-derived cutoff for both axes to
    // preserve stroke direction. Coordinates are physical desktop pixels.
    fn smooth(&mut self, raw: [f64; 2], time_us: u64, smoothing: u32) -> [f64; 2] {
        let mut next = Sample {
            time_us,
            raw,
            filtered: raw,
            velocity: [0.0; 2],
        };
        if let Some(prev) = self.previous {
            let dt = time_us.saturating_sub(prev.time_us) as f64 / 1_000_000.0;
            if smoothing != 0 && dt > 0.0 && dt < 0.1 {
                let derivative = alpha(12.0, dt);
                next.velocity = std::array::from_fn(|i| {
                    prev.velocity[i] + derivative * ((raw[i] - prev.raw[i]) / dt - prev.velocity[i])
                });
                let speed = next.velocity[0].hypot(next.velocity[1]);
                let cutoff = if smoothing == 1 {
                    24.0 + 0.35 * speed
                } else {
                    10.0 + 0.22 * speed
                };
                let amount = alpha(cutoff, dt);
                next.filtered = std::array::from_fn(|i| {
                    prev.filtered[i] + amount * (raw[i] - prev.filtered[i])
                });
            }
        }
        self.previous = Some(next);
        next.filtered
    }
}

#[no_mangle]
pub extern "C" fn isk_pen_new() -> *mut Pen {
    Box::into_raw(Box::default())
}

/// # Safety
/// Pass a live handle from isk_pen_new once, or null.
#[no_mangle]
pub unsafe extern "C" fn isk_pen_free(pen: *mut Pen) {
    if !pen.is_null() {
        drop(Box::from_raw(pen));
    }
}

/// # Safety
/// The handle must be exclusively owned by the caller.
#[no_mangle]
pub unsafe extern "C" fn isk_pen_reset(pen: *mut Pen) {
    if let Some(pen) = pen.as_mut() {
        pen.previous = None;
    }
}

/// # Safety
/// The pen must be exclusively owned by the caller and out must be writable.
#[no_mangle]
pub unsafe extern "C" fn isk_pen_process(
    pen: *mut Pen,
    x: f32,
    y: f32,
    pressure: f32,
    timestamp_us: u64,
    y25: f32,
    y50: f32,
    y75: f32,
    smoothing: u32,
    left: i32,
    top: i32,
    width: u32,
    height: u32,
    dpi: f32,
    out: *mut PenResult,
) -> i32 {
    let Some(pen) = pen.as_mut() else {
        return -1;
    };
    let Some(pressure) = response(pressure, [y25, y50, y75]) else {
        return -1;
    };
    if out.is_null()
        || !(0.0..=1.0).contains(&x)
        || !(0.0..=1.0).contains(&y)
        || width == 0
        || height == 0
        || !dpi.is_finite()
        || dpi <= 0.0
        || smoothing > 2
    {
        return -1;
    }
    let raw = [
        left as f64 + x as f64 * (width - 1) as f64,
        top as f64 + y as f64 * (height - 1) as f64,
    ];
    let [x, y] = pen.smooth(raw, timestamp_us, smoothing);
    let scale = 2540.0 / dpi as f64;
    out.write(PenResult {
        x: x.round() as i32,
        y: y.round() as i32,
        hi_x: (x * scale).round() as i32,
        hi_y: (y * scale).round() as i32,
        pressure,
    });
    0
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn curves_are_monotone_and_bounded() {
        for c in [
            [0.45, 0.70, 0.87],
            [0.25, 0.50, 0.75],
            [0.1, 0.3, 0.6],
            [0.0, 1.0, 1.0],
        ] {
            let mut previous = 0.0;
            for i in 0..=4096 {
                let value = response(i as f32 / 4096.0, c).unwrap();
                assert!((previous..=1.0).contains(&value));
                previous = value;
            }
            assert_eq!(previous, 1.0);
        }
        assert_eq!(response(f32::NAN, [0.0; 3]), None);
        assert_eq!(response(0.8, [0.5, 0.4, 0.2]), None);
    }

    #[test]
    fn filter_adapts_and_resets() {
        let mut pen = Pen::default();
        let origin = [100.0, -200.0];
        assert_eq!(pen.smooth(origin, 1, 1), origin);
        let jitter = pen.smooth([101.0, -200.0], 4167, 1);
        assert!(jitter[0] > 100.0 && jitter[0] < 100.6);
        assert!(pen.smooth([201.0, -200.0], 8334, 1)[0] > 197.0);
        assert_eq!(pen.smooth(origin, 200000, 1), origin);
        unsafe { isk_pen_reset(&mut pen) };
        assert_eq!(pen.smooth([2.0, 3.0], 200001, 2), [2.0, 3.0]);
    }

    #[test]
    fn negative_desktop_edges() {
        let pen = isk_pen_new();
        let mut result = std::mem::MaybeUninit::uninit();
        unsafe {
            assert_eq!(
                isk_pen_process(
                    pen,
                    1.0,
                    0.0,
                    0.75,
                    1,
                    0.25,
                    0.50,
                    0.75,
                    0,
                    -1920,
                    -144,
                    1920,
                    1080,
                    144.0,
                    result.as_mut_ptr()
                ),
                0
            );
            let data = result.assume_init();
            assert_eq!(
                (data.x, data.y, data.hi_y, data.pressure),
                (-1, -144, -2540, 0.75)
            );
            isk_pen_free(pen);
        }
    }
}
