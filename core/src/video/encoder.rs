//! Asynchronous D3D11-aware hardware MFT. Never block on GetEvent or feed
//! an extra surface without a corresponding METransformNeedInput event.
use super::{annexb::Headers, required, Config};
use std::{mem::ManuallyDrop, ptr};
use windows::{
    core::{Interface, Result, GUID},
    Win32::{
        Foundation::{E_FAIL, E_INVALIDARG},
        Graphics::Direct3D11::{ID3D11Device, ID3D11Texture2D},
        Media::MediaFoundation::*,
        System::{Com::CoTaskMemFree, Variant::VARIANT},
    },
};

unsafe fn candidates(codec: GUID) -> Result<Vec<IMFActivate>> {
    let mut raw = ptr::null_mut();
    let mut count = 0;
    let ty = |guid_subtype| MFT_REGISTER_TYPE_INFO {
        guidMajorType: MFMediaType_Video,
        guidSubtype: guid_subtype,
    };
    MFTEnumEx(
        MFT_CATEGORY_VIDEO_ENCODER,
        MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER,
        Some(&ty(MFVideoFormat_NV12)),
        Some(&ty(codec)),
        &mut raw,
        &mut count,
    )?;
    let mut list = Vec::new();
    if !raw.is_null() {
        for activate in std::slice::from_raw_parts_mut(raw, count as usize) {
            if let Some(item) = activate.take() {
                list.push(item);
            }
        }
        CoTaskMemFree(Some(raw.cast()));
    }
    Ok(list)
}

unsafe fn media_type(cfg: &Config, format: GUID) -> Result<IMFMediaType> {
    let ty = MFCreateMediaType()?;
    ty.SetGUID(&MF_MT_MAJOR_TYPE, &MFMediaType_Video)?;
    ty.SetGUID(&MF_MT_SUBTYPE, &format)?;
    let pair = |hi: u32, lo: u32| ((hi as u64) << 32) | lo as u64;
    ty.SetUINT64(&MF_MT_FRAME_SIZE, pair(cfg.width, cfg.height))?;
    ty.SetUINT64(&MF_MT_FRAME_RATE, pair(cfg.fps, 1))?;
    ty.SetUINT64(&MF_MT_PIXEL_ASPECT_RATIO, pair(1, 1))?;
    ty.SetUINT32(&MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive.0 as u32)?;
    ty.SetUINT32(&MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT709.0 as u32)?;
    ty.SetUINT32(&MF_MT_VIDEO_PRIMARIES, MFVideoPrimaries_BT709.0 as u32)?;
    ty.SetUINT32(&MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_16_235.0 as u32)?;
    if format != MFVideoFormat_NV12 {
        ty.SetUINT32(&MF_MT_AVG_BITRATE, cfg.bitrate)?;
        let profile = if cfg.hevc {
            eAVEncH265VProfile_Main_420_8.0
        } else {
            eAVEncH264VProfile_Main.0
        };
        ty.SetUINT32(&MF_MT_MPEG2_PROFILE, profile as u32)?;
    }
    Ok(ty)
}

pub(super) struct Encoder {
    mft: IMFTransform,
    activation: IMFActivate,
    events: IMFMediaEventGenerator,
    api: Option<ICodecAPI>,
    _manager: IMFDXGIDeviceManager,
    headers: Headers,
    pending_inputs: u32,
    hevc: bool,
}

impl Drop for Encoder {
    fn drop(&mut self) {
        unsafe {
            let _ = self.mft.ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
            let _ = self.mft.ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
            let _ = self.activation.ShutdownObject();
        }
    }
}

impl Encoder {
    pub unsafe fn new(device: &ID3D11Device, cfg: &Config) -> Result<Self> {
        let codec = if cfg.hevc {
            MFVideoFormat_HEVC
        } else {
            MFVideoFormat_H264
        };
        let mut error = MF_E_TOPO_CODEC_NOT_FOUND.into();
        for activation in candidates(codec)? {
            match Self::start(device, cfg, codec, &activation) {
                Ok(encoder) => return Ok(encoder),
                Err(e) => {
                    let _ = activation.ShutdownObject();
                    error = e;
                }
            }
        }
        Err(error)
    }

    unsafe fn start(
        device: &ID3D11Device,
        cfg: &Config,
        codec: GUID,
        activation: &IMFActivate,
    ) -> Result<Self> {
        let mft: IMFTransform = activation.ActivateObject()?;
        let attributes = mft.GetAttributes()?;
        attributes.SetUINT32(&MF_TRANSFORM_ASYNC_UNLOCK, 1)?;
        let _ = attributes.SetUINT32(&MF_LOW_LATENCY, 1);
        if attributes.GetUINT32(&MF_SA_D3D11_AWARE)? == 0 {
            return Err(E_FAIL.into());
        }
        let events: IMFMediaEventGenerator = mft.cast()?;
        let (mut token, mut manager) = (0, None);
        MFCreateDXGIDeviceManager(&mut token, &mut manager)?;
        let manager = required(manager)?;
        manager.ResetDevice(device, token)?;
        mft.ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, manager.as_raw() as usize)?;
        let api = mft.cast::<ICodecAPI>().ok();
        if let Some(api) = &api {
            // Driver support varies. The negotiated media types, unlike these
            // best-effort encoder options, must be accepted in full.
            for (option, value) in [
                (CODECAPI_AVLowLatencyMode, VARIANT::from(true)),
                (CODECAPI_AVEncCommonLowLatency, VARIANT::from(true)),
                (CODECAPI_AVEncMPVDefaultBPictureCount, VARIANT::from(0u32)),
                (CODECAPI_AVEncMPVGOPSize, VARIANT::from(cfg.fps * 2)),
                (
                    CODECAPI_AVEncCommonRateControlMode,
                    VARIANT::from(eAVEncCommonRateControlMode_CBR.0 as u32),
                ),
            ] {
                let _ = api.SetValue(&option, &value);
            }
        }
        mft.SetOutputType(0, &media_type(cfg, codec)?, 0)?;
        mft.SetInputType(0, &media_type(cfg, MFVideoFormat_NV12)?, 0)?;
        mft.ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0)?;
        mft.ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0)?;
        Ok(Self {
            mft,
            activation: activation.clone(),
            events,
            api,
            _manager: manager,
            headers: Headers::default(),
            pending_inputs: 0,
            hevc: cfg.hevc,
        })
    }

    pub fn ready(&self) -> bool {
        self.pending_inputs != 0
    }

    pub unsafe fn submit(
        &mut self,
        frame: &ID3D11Texture2D,
        pts: i64,
        duration: i64,
        force_key: bool,
    ) -> Result<()> {
        let sample = MFCreateSample()?;
        let surface = MFCreateDXGISurfaceBuffer(&ID3D11Texture2D::IID, frame, 0, false)?;
        sample.AddBuffer(&surface)?;
        sample.SetSampleTime(pts)?;
        sample.SetSampleDuration(duration)?;
        if force_key {
            if let Some(api) = &self.api {
                let _ = api.SetValue(&CODECAPI_AVEncVideoForceKeyFrame, &VARIANT::from(1u32));
            }
        }
        self.mft.ProcessInput(0, &sample, 0)?;
        self.pending_inputs -= 1;
        Ok(())
    }

    pub unsafe fn poll(&mut self) -> Result<Option<(Vec<u8>, bool)>> {
        // Bound work per call so a malfunctioning driver cannot starve stop.
        for _ in 0..32 {
            let event = match self.events.GetEvent(MF_EVENT_FLAG_NO_WAIT) {
                Ok(e) => e,
                Err(e) if e.code() == MF_E_NO_EVENTS_AVAILABLE => break,
                Err(e) => return Err(e),
            };
            event.GetStatus()?.ok()?;
            let kind = event.GetType()?;
            if kind == METransformNeedInput.0 as u32 {
                self.pending_inputs = self.pending_inputs.saturating_add(1);
            } else if kind == METransformHaveOutput.0 as u32 {
                if let Some(output) = self.output()? {
                    return Ok(Some(output));
                }
            }
        }
        Ok(None)
    }

    unsafe fn output(&mut self) -> Result<Option<(Vec<u8>, bool)>> {
        let info = self.mft.GetOutputStreamInfo(0)?;
        let mut out = MFT_OUTPUT_DATA_BUFFER::default();
        if info.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES.0 as u32 == 0 {
            let sample = MFCreateSample()?;
            let buffer = MFCreateMemoryBuffer(info.cbSize.max(1))?;
            sample.AddBuffer(&buffer)?;
            out.pSample = ManuallyDrop::new(Some(sample));
        }
        let result = self
            .mft
            .ProcessOutput(0, std::slice::from_mut(&mut out), &mut 0);
        let sample = ManuallyDrop::take(&mut out.pSample);
        ManuallyDrop::drop(&mut out.pEvents);
        if let Err(e) = result {
            if e.code() == MF_E_TRANSFORM_NEED_MORE_INPUT {
                return Ok(None);
            }
            if e.code() == MF_E_TRANSFORM_STREAM_CHANGE {
                let ty = self.mft.GetOutputAvailableType(0, 0)?;
                self.mft.SetOutputType(0, &ty, 0)?;
                return Ok(None);
            }
            return Err(e);
        }
        let sample = required(sample)?;
        let key = sample.GetUINT32(&MFSampleExtension_CleanPoint).unwrap_or(0) != 0;
        let buffer = sample.ConvertToContiguousBuffer()?;
        let (mut raw, mut len) = (ptr::null_mut(), 0);
        buffer.Lock(&mut raw, None, Some(&mut len))?;
        if len == 0 || raw.is_null() {
            buffer.Unlock()?;
            return Ok(None);
        }
        let bytes = std::slice::from_raw_parts(raw, len as usize);
        let mut output = self.headers.normalize(bytes, self.hevc, key);
        if output.is_none() {
            // Some MFTs put parameter sets only on the negotiated media type.
            if let Ok(ty) = self.mft.GetOutputCurrentType(0) {
                let len = ty.GetBlobSize(&MF_MT_MPEG_SEQUENCE_HEADER).unwrap_or(0);
                if (1..=65536).contains(&len) {
                    let mut config = vec![0; len as usize];
                    if ty
                        .GetBlob(&MF_MT_MPEG_SEQUENCE_HEADER, &mut config, None)
                        .is_ok()
                    {
                        self.headers.normalize(&config, self.hevc, false);
                        output = self.headers.normalize(bytes, self.hevc, key);
                    }
                }
            }
        }
        buffer.Unlock()?;
        match output {
            Some((bytes, _)) if bytes.is_empty() => Ok(None),
            Some(frame) => Ok(Some(frame)),
            None => Err(E_INVALIDARG.into()),
        }
    }
}
