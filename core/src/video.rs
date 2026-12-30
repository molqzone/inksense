//! Flat C ABI. Open, pump and close one handle on a dedicated MTA thread.
mod annexb;
mod capture;
mod encoder;

use std::{
    cell::Cell,
    ptr,
    time::{Duration, Instant},
};
use windows::{
    core::{Result, HRESULT},
    Win32::{
        Foundation::{E_BOUNDS, E_INVALIDARG, E_POINTER},
        Graphics::Dxgi::DXGI_ERROR_WAIT_TIMEOUT,
        Media::MediaFoundation::{MFShutdown, MFStartup, MFSTARTUP_LITE, MF_VERSION},
        System::Com::{CoInitializeEx, CoUninitialize, COINIT_MULTITHREADED},
    },
};

thread_local! { static LAST_ERROR:Cell<i32>=const { Cell::new(0) }; }

fn required<T>(item: Option<T>) -> Result<T> {
    item.ok_or_else(|| E_POINTER.into())
}

struct Runtime;
impl Runtime {
    unsafe fn start() -> Result<Self> {
        CoInitializeEx(None, COINIT_MULTITHREADED).ok()?;
        if let Err(e) = MFStartup(MF_VERSION, MFSTARTUP_LITE) {
            CoUninitialize();
            return Err(e);
        }
        Ok(Self)
    }
}
impl Drop for Runtime {
    fn drop(&mut self) {
        unsafe {
            let _ = MFShutdown();
            CoUninitialize();
        }
    }
}

struct Config {
    left: i32,
    top: i32,
    width: u32,
    height: u32,
    fps: u32,
    bitrate: u32,
    hevc: bool,
}

pub struct Video {
    cfg: Config,
    encoder: encoder::Encoder,
    capture: capture::Capture,
    clock: Instant,
    next_frame: Duration,
    force_key: bool,
    submitted: Option<Instant>,
    priming: bool,
    // Last field: release all D3D/MF objects before tearing down COM.
    _runtime: Runtime,
}

impl Video {
    unsafe fn start(cfg: Config) -> Result<Self> {
        if !(2..=16384).contains(&cfg.width)
            || !(2..=16384).contains(&cfg.height)
            || (cfg.width | cfg.height) & 1 != 0
            || !(1..=240).contains(&cfg.fps)
            || cfg.bitrate == 0
        {
            return Err(E_INVALIDARG.into());
        }
        let runtime = Runtime::start()?;
        let capture = capture::Capture::new(&cfg)?;
        let encoder = encoder::Encoder::new(&capture.device, &cfg)?;
        Ok(Self {
            cfg,
            encoder,
            capture,
            clock: Instant::now(),
            next_frame: Duration::ZERO,
            force_key: false,
            submitted: None,
            priming: true,
            _runtime: runtime,
        })
    }

    unsafe fn next(&mut self) -> Result<Option<(Vec<u8>, bool)>> {
        if let Some(frame) = self.encoder.poll()? {
            self.priming = false;
            self.submitted = None;
            return Ok(Some(frame));
        }
        if self
            .submitted
            .is_some_and(|t| t.elapsed() > Duration::from_secs(2))
        {
            return Err(DXGI_ERROR_WAIT_TIMEOUT.into());
        }
        let now = self.clock.elapsed();
        if !self.encoder.ready() || now < self.next_frame {
            return Ok(None);
        }
        let Some(texture) = self
            .capture
            .next(&self.cfg, self.force_key || self.priming)?
        else {
            return Ok(None);
        };
        let period = Duration::from_secs_f64(1.0 / self.cfg.fps as f64);
        self.next_frame = now + period;
        let ticks = |t: Duration| (t.as_nanos() / 100) as i64;
        self.encoder
            .submit(&texture, ticks(now), ticks(period), self.force_key)?;
        self.force_key = false;
        self.submitted.get_or_insert_with(Instant::now);
        Ok(None)
    }
}

fn save_error(hr: HRESULT) {
    LAST_ERROR.set(hr.0);
}

#[no_mangle]
pub extern "C" fn isk_video_error() -> i32 {
    LAST_ERROR.get()
}

/// # Safety
/// hdr_out must be writable. The returned handle belongs to this thread.
#[no_mangle]
pub unsafe extern "C" fn isk_video_open(
    left: i32,
    top: i32,
    width: u32,
    height: u32,
    fps: u32,
    bitrate: u32,
    codec: u32,
    hdr_out: *mut u32,
) -> *mut Video {
    LAST_ERROR.set(0);
    if hdr_out.is_null() || !matches!(codec, 1 | 2) {
        save_error(E_INVALIDARG);
        return ptr::null_mut();
    }
    hdr_out.write(0);
    match Video::start(Config {
        left,
        top,
        width,
        height,
        fps,
        bitrate,
        hevc: codec == 2,
    }) {
        Ok(state) => {
            hdr_out.write(state.capture.hdr() as u32);
            Box::into_raw(Box::new(state))
        }
        Err(e) => {
            save_error(e.code());
            ptr::null_mut()
        }
    }
}

/// # Safety
/// The handle must be live and exclusive. buffer must be writable for
/// capacity bytes and flags_out for a u32, with no overlapping storage.
#[no_mangle]
pub unsafe extern "C" fn isk_video_next(
    handle: *mut Video,
    request_idr: u32,
    buffer: *mut u8,
    capacity: u32,
    flags_out: *mut u32,
) -> i32 {
    if handle.is_null() || buffer.is_null() || flags_out.is_null() {
        save_error(E_POINTER);
        return -1;
    }
    flags_out.write(0);
    let video = &mut *handle;
    video.force_key |= request_idr != 0;
    match video.next() {
        Ok(Some((data, key))) => {
            if data.len() > capacity as usize || data.len() > i32::MAX as usize {
                save_error(E_BOUNDS);
                return -2;
            }
            ptr::copy_nonoverlapping(data.as_ptr(), buffer, data.len());
            flags_out.write(key as u32);
            data.len() as i32
        }
        Ok(None) => 0,
        Err(e) => {
            save_error(e.code());
            -1
        }
    }
}

/// # Safety
/// Pass a live handle once, on its original thread, or null.
#[no_mangle]
pub unsafe extern "C" fn isk_video_close(handle: *mut Video) {
    if !handle.is_null() {
        drop(Box::from_raw(handle));
    }
}
