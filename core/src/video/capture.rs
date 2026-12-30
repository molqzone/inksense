//! DXGI desktop duplication -> optional scRGB compute pass -> NV12.
//! Only the final compressed access unit ever crosses into system memory.
use super::{required, Config};
use std::mem::ManuallyDrop;
use windows::{
    core::{s, Interface, Result, PCSTR},
    Win32::{
        Foundation::HMODULE,
        Graphics::{
            Direct3D::{Fxc::D3DCompile, ID3DBlob, D3D_DRIVER_TYPE_UNKNOWN},
            Direct3D11::*,
            Dxgi::{Common::*, *},
        },
    },
};

unsafe fn texture(
    device: &ID3D11Device,
    width: u32,
    height: u32,
    format: DXGI_FORMAT,
    bind: D3D11_BIND_FLAG,
) -> Result<ID3D11Texture2D> {
    let desc = D3D11_TEXTURE2D_DESC {
        Width: width,
        Height: height,
        Format: format,
        MipLevels: 1,
        ArraySize: 1,
        SampleDesc: DXGI_SAMPLE_DESC {
            Count: 1,
            Quality: 0,
        },
        Usage: D3D11_USAGE_DEFAULT,
        BindFlags: bind.0 as u32,
        ..Default::default()
    };
    let mut result = None;
    device.CreateTexture2D(&desc, None, Some(&mut result))?;
    required(result)
}

unsafe fn compile_tonemap() -> Result<ID3DBlob> {
    let code = include_bytes!("tonemap.hlsl");
    let mut blob = None;
    D3DCompile(
        code.as_ptr().cast(),
        code.len(),
        PCSTR::null(),
        None,
        None,
        s!("main"),
        s!("cs_5_0"),
        0,
        0,
        &mut blob,
        None,
    )?;
    required(blob)
}

struct ToneMap {
    shader: ID3D11ComputeShader,
    source: ID3D11ShaderResourceView,
    dest: ID3D11UnorderedAccessView,
}

impl ToneMap {
    unsafe fn create(
        device: &ID3D11Device,
        input: &ID3D11Texture2D,
        output: &ID3D11Texture2D,
    ) -> Result<Self> {
        let blob = compile_tonemap()?;
        let bytes =
            std::slice::from_raw_parts(blob.GetBufferPointer().cast(), blob.GetBufferSize());
        let (mut shader, mut source, mut dest) = (None, None, None);
        device.CreateComputeShader(bytes, None, Some(&mut shader))?;
        device.CreateShaderResourceView(input, None, Some(&mut source))?;
        device.CreateUnorderedAccessView(output, None, Some(&mut dest))?;
        Ok(Self {
            shader: required(shader)?,
            source: required(source)?,
            dest: required(dest)?,
        })
    }

    unsafe fn run(&self, context: &ID3D11DeviceContext, width: u32, height: u32) {
        context.CSSetShader(&self.shader, None);
        context.CSSetShaderResources(0, Some(&[Some(self.source.clone())]));
        context.CSSetUnorderedAccessViews(0, 1, Some(&Some(self.dest.clone())), None);
        context.Dispatch(width.div_ceil(8), height.div_ceil(8), 1);
        context.CSSetUnorderedAccessViews(0, 1, Some(&None), None);
        context.CSSetShaderResources(0, Some(&[None]));
    }
}

unsafe fn find_output(cfg: &Config) -> Result<(IDXGIAdapter1, IDXGIOutput)> {
    let factory: IDXGIFactory1 = CreateDXGIFactory1()?;
    for i in 0.. {
        let adapter = factory.EnumAdapters1(i)?;
        for j in 0.. {
            let Ok(output) = adapter.EnumOutputs(j) else {
                break;
            };
            let desc = output.GetDesc()?;
            let r = desc.DesktopCoordinates;
            if desc.AttachedToDesktop.as_bool() && (r.left, r.top) == (cfg.left, cfg.top) {
                return Ok((adapter, output));
            }
        }
    }
    Err(DXGI_ERROR_NOT_FOUND.into())
}

pub(super) struct Capture {
    pub device: ID3D11Device,
    context: ID3D11DeviceContext,
    duplication: IDXGIOutputDuplication,
    converter: Converter,
    have_desktop: bool,
}

struct Converter {
    desktop: ID3D11Texture2D,
    tone_map: Option<ToneMap>,
    width: u32,
    height: u32,
    processor: ID3D11VideoProcessor,
    enumerator: ID3D11VideoProcessorEnumerator,
    source: ID3D11VideoProcessorInputView,
}

impl Capture {
    pub fn hdr(&self) -> bool {
        self.converter.tone_map.is_some()
    }

    pub unsafe fn new(cfg: &Config) -> Result<Self> {
        let (adapter, output) = find_output(cfg)?;
        let (mut device, mut context) = (None, None);
        D3D11CreateDevice(
            &adapter,
            D3D_DRIVER_TYPE_UNKNOWN,
            HMODULE::default(),
            D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT,
            None,
            D3D11_SDK_VERSION,
            Some(&mut device),
            None,
            Some(&mut context),
        )?;
        let device = required(device)?;
        let context = required(context)?;
        // The Media Foundation encoder also submits GPU work from its own threads.
        let _ = context
            .cast::<ID3D11Multithread>()?
            .SetMultithreadProtected(true);
        let hdr = output
            .cast::<IDXGIOutput6>()
            .and_then(|o| o.GetDesc1())
            .is_ok_and(|d| d.ColorSpace == DXGI_COLOR_SPACE_RGB_FULL_G2084_NONE_P2020);
        let duplication = if hdr {
            output.cast::<IDXGIOutput5>()?.DuplicateOutput1(
                &device,
                0,
                &[DXGI_FORMAT_R16G16B16A16_FLOAT],
            )?
        } else {
            output.cast::<IDXGIOutput1>()?.DuplicateOutput(&device)?
        };
        let desc = duplication.GetDesc();
        let converter = Converter::new(&device, &context, cfg, desc, hdr)?;
        Ok(Self {
            device,
            context,
            duplication,
            converter,
            have_desktop: false,
        })
    }
}

impl Converter {
    unsafe fn new(
        device: &ID3D11Device,
        context: &ID3D11DeviceContext,
        cfg: &Config,
        desc: DXGI_OUTDUPL_DESC,
        hdr: bool,
    ) -> Result<Self> {
        let (w, h) = (desc.ModeDesc.Width, desc.ModeDesc.Height);
        let format = desc.ModeDesc.Format;
        let desktop = texture(
            device,
            w,
            h,
            format,
            D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET,
        )?;
        let (rgb, tone_map) = match format {
            DXGI_FORMAT_R16G16B16A16_FLOAT => {
                let rgb = texture(
                    device,
                    w,
                    h,
                    DXGI_FORMAT_R8G8B8A8_UNORM,
                    D3D11_BIND_UNORDERED_ACCESS | D3D11_BIND_SHADER_RESOURCE,
                )?;
                let tone_map = ToneMap::create(device, &desktop, &rgb)?;
                (rgb, Some(tone_map))
            }
            DXGI_FORMAT_B8G8R8A8_UNORM if !hdr => (desktop.clone(), None),
            _ => return Err(DXGI_ERROR_UNSUPPORTED.into()),
        };
        let video: ID3D11VideoDevice = device.cast()?;
        let vc: ID3D11VideoContext1 = context.cast()?;
        let rate = DXGI_RATIONAL {
            Numerator: cfg.fps,
            Denominator: 1,
        };
        let enumerator =
            video.CreateVideoProcessorEnumerator(&D3D11_VIDEO_PROCESSOR_CONTENT_DESC {
                InputFrameFormat: D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE,
                InputFrameRate: rate,
                OutputFrameRate: rate,
                InputWidth: w,
                InputHeight: h,
                OutputWidth: cfg.width,
                OutputHeight: cfg.height,
                Usage: D3D11_VIDEO_USAGE_OPTIMAL_SPEED,
            })?;
        let processor = video.CreateVideoProcessor(&enumerator, 0)?;
        vc.VideoProcessorSetStreamAutoProcessingMode(&processor, 0, false);
        vc.VideoProcessorSetStreamFrameFormat(&processor, 0, D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
        vc.VideoProcessorSetStreamColorSpace1(
            &processor,
            0,
            DXGI_COLOR_SPACE_RGB_FULL_G22_NONE_P709,
        );
        vc.VideoProcessorSetOutputColorSpace1(
            &processor,
            DXGI_COLOR_SPACE_YCBCR_STUDIO_G22_LEFT_P709,
        );
        let rotation = match desc.Rotation {
            DXGI_MODE_ROTATION_ROTATE90 => D3D11_VIDEO_PROCESSOR_ROTATION_90,
            DXGI_MODE_ROTATION_ROTATE180 => D3D11_VIDEO_PROCESSOR_ROTATION_180,
            DXGI_MODE_ROTATION_ROTATE270 => D3D11_VIDEO_PROCESSOR_ROTATION_270,
            _ => D3D11_VIDEO_PROCESSOR_ROTATION_IDENTITY,
        };
        vc.VideoProcessorSetStreamRotation(
            &processor,
            0,
            rotation != D3D11_VIDEO_PROCESSOR_ROTATION_IDENTITY,
            rotation,
        );
        let mut source = None;
        video.CreateVideoProcessorInputView(
            &rgb,
            &enumerator,
            &D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC {
                ViewDimension: D3D11_VPIV_DIMENSION_TEXTURE2D,
                ..Default::default()
            },
            Some(&mut source),
        )?;
        Ok(Self {
            width: w,
            height: h,
            desktop,
            tone_map,
            processor,
            enumerator,
            source: required(source)?,
        })
    }
}

impl Capture {
    /// Retain the most recent RGB image on the GPU so a lost IDR can be
    /// replaced even when the desktop isn't changing.
    pub unsafe fn next(&mut self, cfg: &Config, force: bool) -> Result<Option<ID3D11Texture2D>> {
        let mut info = DXGI_OUTDUPL_FRAME_INFO::default();
        let mut resource = None;
        match self
            .duplication
            .AcquireNextFrame(3, &mut info, &mut resource)
        {
            Ok(()) => {
                let changed = !self.have_desktop || info.LastPresentTime != 0;
                let copied = required(resource)
                    .and_then(|r| r.cast::<ID3D11Texture2D>())
                    .map(|src| {
                        if changed {
                            self.context.CopyResource(&self.converter.desktop, &src);
                        }
                    });
                self.duplication.ReleaseFrame()?;
                copied?;
                self.have_desktop = true;
                if !changed && !force {
                    return Ok(None);
                }
            }
            Err(e) if e.code() == DXGI_ERROR_WAIT_TIMEOUT => {
                if !self.have_desktop || !force {
                    return Ok(None);
                }
            }
            Err(e) => return Err(e),
        }
        self.converter
            .convert(&self.device, &self.context, cfg)
            .map(Some)
    }
}

impl Converter {
    unsafe fn convert(
        &self,
        device: &ID3D11Device,
        context: &ID3D11DeviceContext,
        cfg: &Config,
    ) -> Result<ID3D11Texture2D> {
        if let Some(tone) = &self.tone_map {
            tone.run(context, self.width, self.height);
        }
        let frame = texture(
            device,
            cfg.width,
            cfg.height,
            DXGI_FORMAT_NV12,
            D3D11_BIND_RENDER_TARGET | D3D11_BIND_VIDEO_ENCODER,
        )?;
        let mut dst = None;
        device
            .cast::<ID3D11VideoDevice>()?
            .CreateVideoProcessorOutputView(
                &frame,
                &self.enumerator,
                &D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC {
                    ViewDimension: D3D11_VPOV_DIMENSION_TEXTURE2D,
                    ..Default::default()
                },
                Some(&mut dst),
            )?;
        let vc: ID3D11VideoContext = context.cast()?;
        let dst = required(dst)?;
        let mut stream = D3D11_VIDEO_PROCESSOR_STREAM {
            Enable: true.into(),
            pInputSurface: ManuallyDrop::new(Some(self.source.clone())),
            ..Default::default()
        };
        let result = vc.VideoProcessorBlt(&self.processor, &dst, 0, std::slice::from_ref(&stream));
        ManuallyDrop::drop(&mut stream.pInputSurface);
        result?;
        Ok(frame)
    }
}

#[cfg(test)]
#[test]
fn tone_map_compiles() {
    unsafe {
        assert!(compile_tonemap().unwrap().GetBufferSize() > 0);
    }
}

// Explicitly opt in on a Windows GPU machine. Feed solid synthetic colors
// through both video passes without ever acquiring the desktop or a window.
#[cfg(test)]
unsafe fn encode_test_picture(hevc: bool, hdr: bool) -> Result<()> {
    use super::{encoder::Encoder, Runtime};
    use std::time::{Duration, Instant};
    use windows::Win32::Graphics::Direct3D::D3D_DRIVER_TYPE_HARDWARE;
    let _runtime = Runtime::start()?;
    let cfg = Config {
        left: 0,
        top: 0,
        width: 1280,
        height: 720,
        fps: 60,
        bitrate: 8_000_000,
        hevc,
    };
    let (mut device, mut context) = (None, None);
    D3D11CreateDevice(
        None,
        D3D_DRIVER_TYPE_HARDWARE,
        HMODULE::default(),
        D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT,
        None,
        D3D11_SDK_VERSION,
        Some(&mut device),
        None,
        Some(&mut context),
    )?;
    let device = required(device)?;
    let context = required(context)?;
    let _ = context
        .cast::<ID3D11Multithread>()?
        .SetMultithreadProtected(true);
    let desc = DXGI_OUTDUPL_DESC {
        ModeDesc: DXGI_MODE_DESC {
            Width: cfg.width,
            Height: cfg.height,
            Format: if hdr {
                DXGI_FORMAT_R16G16B16A16_FLOAT
            } else {
                DXGI_FORMAT_B8G8R8A8_UNORM
            },
            ..Default::default()
        },
        ..Default::default()
    };
    let converter = Converter::new(&device, &context, &cfg, desc, hdr).expect("video processor");
    let mut view = None;
    device.CreateRenderTargetView(&converter.desktop, None, Some(&mut view))?;
    context.ClearRenderTargetView(&required(view)?, &[0.25, 0.5, 1.5, 1.0]);
    let mut encoder = Encoder::new(&device, &cfg).expect("hardware MFT");
    let start = Instant::now();
    let mut index = 0;
    let mut frames = 0;
    let mut requested = false;
    while start.elapsed() < Duration::from_secs(4) {
        if let Some((data, key)) = encoder.poll().expect("MFT output") {
            assert!(data.starts_with(&[0, 0, 0, 1]));
            if frames == 0 {
                assert!(key, "first access unit must be a keyframe");
            }
            if requested && key {
                return Ok(());
            }
            frames += 1;
            assert!(frames < 24, "encoder did not honor IDR request");
        }
        if encoder.ready() {
            let texture = converter
                .convert(&device, &context, &cfg)
                .expect("GPU conversion");
            let force = frames >= 3 && !requested;
            encoder
                .submit(&texture, index * 166667, 166667, force)
                .expect("MFT input");
            requested |= force;
            index += 1;
        }
        std::thread::sleep(Duration::from_millis(2));
    }
    panic!("no encoded keyframe after {index} inputs");
}

#[cfg(test)]
#[test]
#[ignore = "requires a D3D11 GPU with a hardware H.264 encoder"]
fn gpu_avc() {
    unsafe {
        encode_test_picture(false, false).unwrap();
    }
}

#[cfg(test)]
#[test]
#[ignore = "requires a D3D11 GPU with a hardware HEVC encoder"]
fn gpu_hevc_hdr() {
    unsafe {
        encode_test_picture(true, true).unwrap();
    }
}
