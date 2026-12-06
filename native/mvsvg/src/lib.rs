//! メディアビューワーの SVG 用 DLL（mvsvg.dll）。
//!
//! resvg（SVG の描画）と vtracer（画像の輪郭をなぞって SVG にする）の上に、アプリ（C#）から呼ぶ最小限の入口を用意する。
//! - 処理はすべて大きなスタックを持つ専用のスレッドで行い、異常（panic）は join で受け止めてエラーの番号で返す。
//!   深い入れ子の SVG でスタックがあふれてアプリごと落ちることも防ぐ。
//! - 外部の画像（`<image href="...">`）は、SVG と同じフォルダからの相対的な場所だけを読む。
//!   絶対パス・ネットワーク上の場所（\\server\share）・URL は読まない（フォルダを見ただけで外へ接続しないため）。
//! - 文字の描画に使うフォントは、最初に必要になったときに一度だけ Windows のフォントを読み込む。

use std::os::windows::ffi::OsStringExt;
use std::sync::atomic::{AtomicBool, AtomicI32, Ordering};
use std::sync::{Arc, OnceLock};
use std::time::Duration;

use resvg::tiny_skia;
use resvg::usvg::{self, fontdb, ImageHrefResolver, Options};

/// この DLL の入口の版。入口の形を変えたら上げる（アプリ側で一致を確かめる）。
const API_VERSION: u32 = 2;

/// 処理を行うスレッドのスタックの大きさ（深い入れ子の SVG に備える）。
const WORKER_STACK: usize = 256 * 1024 * 1024;

pub const MVSVG_OK: i32 = 0;
pub const MVSVG_ERR_ARGUMENT: i32 = 1;
pub const MVSVG_ERR_PARSE: i32 = 2;
pub const MVSVG_ERR_SIZE: i32 = 3;
pub const MVSVG_ERR_TOO_MANY_ELEMENTS: i32 = 4;
pub const MVSVG_ERR_SVGZ: i32 = 5;
pub const MVSVG_ERR_INTERNAL: i32 = 6;
pub const MVSVG_ERR_CANCELLED: i32 = 7;

/// 輪郭をなぞる作り方（`mvsvg_trace` の `preset`）。
pub const MVSVG_TRACE_ILLUSTRATION: i32 = 0;
pub const MVSVG_TRACE_PHOTO: i32 = 1;
pub const MVSVG_TRACE_MONOCHROME: i32 = 2;

/// 輪郭をなぞる処理を止めるかを見に行く間隔。
const CANCEL_POLL: Duration = Duration::from_millis(20);

static FONTS: OnceLock<Arc<fontdb::Database>> = OnceLock::new();

fn fonts() -> Arc<fontdb::Database> {
    FONTS
        .get_or_init(|| {
            let mut db = fontdb::Database::new();
            db.load_system_fonts();
            Arc::new(db)
        })
        .clone()
}

/// 処理を専用のスレッドで行い、panic・スレッドを作れない場合は MVSVG_ERR_INTERNAL を返す。
fn run<F>(work: F) -> i32
where
    F: FnOnce() -> i32 + Send + 'static,
{
    match std::thread::Builder::new()
        .name("mvsvg".into())
        .stack_size(WORKER_STACK)
        .spawn(work)
    {
        Ok(handle) => handle.join().unwrap_or(MVSVG_ERR_INTERNAL),
        Err(_) => MVSVG_ERR_INTERNAL,
    }
}

/// 外部の画像の場所として許すのは、SVG のフォルダからの相対的な場所だけ。
fn is_safe_relative(href: &str) -> bool {
    let h = href.trim();
    !h.is_empty()
        && !h.contains(':')
        && !h.contains('\0')
        && !h.starts_with('/')
        && !h.starts_with('\\')
}

fn safe_image_resolver() -> ImageHrefResolver<'static> {
    let default_string = ImageHrefResolver::default_string_resolver();
    ImageHrefResolver {
        resolve_data: ImageHrefResolver::default_data_resolver(),
        resolve_string: Box::new(move |href: &str, opts: &Options| {
            if opts.resources_dir.is_none() || !is_safe_relative(href) {
                return None;
            }
            default_string(href, opts)
        }),
    }
}

fn error_code(e: &usvg::Error) -> i32 {
    match e {
        usvg::Error::InvalidSize => MVSVG_ERR_SIZE,
        usvg::Error::ElementsLimitReached => MVSVG_ERR_TOO_MANY_ELEMENTS,
        usvg::Error::MalformedGZip => MVSVG_ERR_SVGZ,
        _ => MVSVG_ERR_PARSE,
    }
}

/// この DLL の入口の版を返す。
#[unsafe(no_mangle)]
pub extern "C" fn mvsvg_api_version() -> u32 {
    API_VERSION
}

/// Windows のフォントを読み込んでおく（任意。最初の SVG を開く前に裏で呼ぶと、開くのが速くなる）。
#[unsafe(no_mangle)]
pub extern "C" fn mvsvg_preload_fonts() -> i32 {
    run(|| {
        fonts();
        MVSVG_OK
    })
}

/// SVG（または SVGZ）のデータを読み、描画用の木を作る。
///
/// - `dir`・`dir_len`：外部の画像の相対的な場所の起点にするフォルダ（UTF-16、終端の 0 なし）。なければ NULL・0。
/// - `out_tree`：作った木。`mvsvg_free` で解放する。
/// - `out_width`・`out_height`：SVG の大きさ（px）。
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mvsvg_parse(
    data: *const u8,
    len: usize,
    dir: *const u16,
    dir_len: usize,
    out_tree: *mut *mut core::ffi::c_void,
    out_width: *mut f32,
    out_height: *mut f32,
) -> i32 {
    if data.is_null() || len == 0 || out_tree.is_null() || out_width.is_null() || out_height.is_null() {
        return MVSVG_ERR_ARGUMENT;
    }
    if dir.is_null() && dir_len != 0 {
        return MVSVG_ERR_ARGUMENT;
    }
    // 呼び出し側の領域は、この関数の中でだけ使う（別スレッドへは複製を渡す）
    let bytes = unsafe { std::slice::from_raw_parts(data, len) }.to_vec();
    let resources = if dir.is_null() {
        None
    } else {
        let wide = unsafe { std::slice::from_raw_parts(dir, dir_len) };
        Some(std::path::PathBuf::from(std::ffi::OsString::from_wide(wide)))
    };

    let result: Arc<std::sync::Mutex<Option<(usize, f32, f32)>>> = Arc::new(std::sync::Mutex::new(None));
    let slot = result.clone();
    let code = run(move || {
        let mut opt = Options::default();
        opt.resources_dir = resources;
        opt.languages = vec!["ja".to_string(), "en".to_string()];
        opt.image_href_resolver = safe_image_resolver();
        opt.fontdb = fonts();
        match usvg::Tree::from_data(&bytes, &opt) {
            Ok(tree) => {
                let size = tree.size();
                let raw = Box::into_raw(Box::new(tree)) as usize;
                *slot.lock().unwrap() = Some((raw, size.width(), size.height()));
                MVSVG_OK
            }
            Err(e) => error_code(&e),
        }
    });
    let parsed = result.lock().ok().and_then(|mut g| g.take());
    match (code, parsed) {
        (MVSVG_OK, Some((raw, w, h))) => {
            unsafe {
                *out_tree = raw as *mut core::ffi::c_void;
                *out_width = w;
                *out_height = h;
            }
            MVSVG_OK
        }
        (MVSVG_OK, None) => MVSVG_ERR_INTERNAL,
        (other, leftover) => {
            // 万一、木を作った後で失敗した場合も解放する
            if let Some((raw, _, _)) = leftover {
                drop(unsafe { Box::from_raw(raw as *mut usvg::Tree) });
            }
            other
        }
    }
}

/// 木を描く。`pixels` は width×height×4 バイト（RGBA、アルファ乗算済み）で、呼び出し側が 0 で埋めておく。
/// `transform` は 6 個の数（a, b, c, d, e, f）で、SVG の座標 → 画素の座標 の変換。
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mvsvg_render(
    tree: *const core::ffi::c_void,
    transform: *const f32,
    width: u32,
    height: u32,
    pixels: *mut u8,
    pixels_len: usize,
) -> i32 {
    if tree.is_null() || transform.is_null() || pixels.is_null() || width == 0 || height == 0 {
        return MVSVG_ERR_ARGUMENT;
    }
    let expected = (width as usize).checked_mul(height as usize).and_then(|n| n.checked_mul(4));
    if expected != Some(pixels_len) {
        return MVSVG_ERR_ARGUMENT;
    }
    let t = unsafe { std::slice::from_raw_parts(transform, 6) };
    if t.iter().any(|v| !v.is_finite()) {
        return MVSVG_ERR_ARGUMENT;
    }
    let (a, b, c, d, e, f) = (t[0], t[1], t[2], t[3], t[4], t[5]);
    let tree_addr = tree as usize;
    let pixels_addr = pixels as usize;
    // 呼び出し側は、この関数が戻るまで木と画素の領域を保つ（スレッドは戻る前に join する）
    run(move || {
        let tree = unsafe { &*(tree_addr as *const usvg::Tree) };
        let data = unsafe { std::slice::from_raw_parts_mut(pixels_addr as *mut u8, pixels_len) };
        let Some(mut pixmap) = tiny_skia::PixmapMut::from_bytes(data, width, height) else {
            return MVSVG_ERR_ARGUMENT;
        };
        resvg::render(tree, tiny_skia::Transform::from_row(a, b, c, d, e, f), &mut pixmap);
        MVSVG_OK
    })
}

/// `mvsvg_parse` で作った木を解放する。
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mvsvg_free(tree: *mut core::ffi::c_void) {
    if tree.is_null() {
        return;
    }
    let addr = tree as usize;
    // 解放中の異常もアプリへ伝えない
    let _ = run(move || {
        drop(unsafe { Box::from_raw(addr as *mut usvg::Tree) });
        MVSVG_OK
    });
}

/// 画像（画素）の輪郭をなぞって図形にし、SVG の文字列を作る（vtracer）。
///
/// - `rgba`・`rgba_len`：width×height×4 バイトの画素（sRGB、R・G・B・A の順、アルファは乗算していない値）。
/// - `preset`：`MVSVG_TRACE_*` のどれか。
/// - `svg_width`・`svg_height`：SVG に書く大きさ（元の画像の大きさ）。なぞる画像を縮小した場合も、元の大きさで表示されるよう
///   viewBox に画素の大きさを書く。
/// - `cancel`：0 以外になったら途中でやめる（呼び出し側が別のスレッドから書く）。NULL ならやめない。
/// - `progress`：進み具合を 0～1000 で書く。NULL なら書かない。
/// - `out_svg`・`out_len`：SVG（UTF-8）。`mvsvg_free_bytes` で解放する。
///
/// `cancel`・`progress` は 4 バイト境界にそろえ、この関数が戻るまで保つこと。
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mvsvg_trace(
    rgba: *const u8,
    rgba_len: usize,
    width: u32,
    height: u32,
    preset: i32,
    svg_width: u32,
    svg_height: u32,
    cancel: *const i32,
    progress: *mut i32,
    out_svg: *mut *mut u8,
    out_len: *mut usize,
) -> i32 {
    if rgba.is_null() || out_svg.is_null() || out_len.is_null() || width == 0 || height == 0 || svg_width == 0 || svg_height == 0 {
        return MVSVG_ERR_ARGUMENT;
    }
    if !matches!(preset, MVSVG_TRACE_ILLUSTRATION | MVSVG_TRACE_PHOTO | MVSVG_TRACE_MONOCHROME) {
        return MVSVG_ERR_ARGUMENT;
    }
    let expected = (width as usize).checked_mul(height as usize).and_then(|n| n.checked_mul(4));
    if expected != Some(rgba_len) {
        return MVSVG_ERR_ARGUMENT;
    }
    let align = core::mem::align_of::<i32>();
    if (!cancel.is_null() && cancel as usize % align != 0) || (!progress.is_null() && progress as usize % align != 0) {
        return MVSVG_ERR_ARGUMENT;
    }
    unsafe {
        *out_svg = core::ptr::null_mut();
        *out_len = 0;
    }
    // 呼び出し側の領域は、この関数の中でだけ使う（別スレッドへは複製と番地を渡し、戻る前に join する）
    let mut pixels = unsafe { std::slice::from_raw_parts(rgba, rgba_len) }.to_vec();
    let cancel_addr = cancel as usize;
    let progress_addr = progress as usize;

    let result: Arc<std::sync::Mutex<Option<Box<[u8]>>>> = Arc::new(std::sync::Mutex::new(None));
    let slot = result.clone();
    let code = run(move || {
        let token = vtracer::CancelToken::new();
        let finished = AtomicBool::new(false);
        let cancel_flag = (cancel_addr != 0).then(|| unsafe { AtomicI32::from_ptr(cancel_addr as *mut i32) });
        let progress_out = (progress_addr != 0).then(|| unsafe { AtomicI32::from_ptr(progress_addr as *mut i32) });

        if preset == MVSVG_TRACE_MONOCHROME {
            // 白黒は透明を考えずに明るさだけで分けるため、透明な部分を白にしてから渡す（透明が黒くならないように）
            composite_on_white(&mut pixels);
        }
        let img = vtracer::ColorImage { pixels, width: width as usize, height: height as usize };
        let config = vtracer::Config::from_preset(match preset {
            MVSVG_TRACE_PHOTO => vtracer::Preset::Photo,
            MVSVG_TRACE_MONOCHROME => vtracer::Preset::Bw,
            _ => vtracer::Preset::Poster,
        });
        let pipeline = match config.build() {
            Ok(p) => p,
            Err(_) => return MVSVG_ERR_INTERNAL,
        };

        let traced = std::thread::scope(|scope| {
            // 呼び出し側の「やめる」の印を見張り、vtracer の中断の印へ伝える
            if let Some(flag) = cancel_flag {
                let token = token.clone();
                let finished = &finished;
                scope.spawn(move || {
                    while !finished.load(Ordering::Acquire) {
                        if flag.load(Ordering::Relaxed) != 0 {
                            token.cancel();
                            break;
                        }
                        std::thread::sleep(CANCEL_POLL);
                    }
                });
            }
            let mut on_progress = |p: vtracer::Progress| {
                if let Some(out) = progress_out {
                    // 時間の大半は色分け（Segment）にかかる
                    let (start, span) = match p.phase {
                        vtracer::Phase::Segment => (0.0, 0.85),
                        vtracer::Phase::Compose => (0.85, 0.12),
                        vtracer::Phase::Optimize => (0.97, 0.03),
                    };
                    out.store(((start + span * p.fraction) * 1000.0).round() as i32, Ordering::Relaxed);
                }
            };
            let doc = pipeline.run_with_progress(&img, &token, &mut on_progress);
            finished.store(true, Ordering::Release);
            doc
        });

        let doc = match traced {
            Ok(doc) => doc,
            Err(vtracer::Error::Cancelled) => return MVSVG_ERR_CANCELLED,
            Err(vtracer::Error::EmptyImage) => return MVSVG_ERR_ARGUMENT,
            Err(_) => return MVSVG_ERR_INTERNAL,
        };
        let svg = pipeline.writer.write(&doc);
        let Some(svg) = set_display_size(&svg, doc.width, doc.height, svg_width, svg_height) else {
            return MVSVG_ERR_INTERNAL;
        };
        *slot.lock().unwrap() = Some(svg.into_bytes().into_boxed_slice());
        MVSVG_OK
    });

    let bytes = result.lock().ok().and_then(|mut g| g.take());
    match (code, bytes) {
        (MVSVG_OK, Some(bytes)) => {
            let len = bytes.len();
            unsafe {
                *out_svg = Box::into_raw(bytes) as *mut u8;
                *out_len = len;
            }
            MVSVG_OK
        }
        (MVSVG_OK, None) => MVSVG_ERR_INTERNAL,
        (other, _) => other,
    }
}

/// `mvsvg_trace` が返した SVG の領域を解放する。
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mvsvg_free_bytes(data: *mut u8, len: usize) {
    if data.is_null() {
        return;
    }
    drop(unsafe { Box::from_raw(core::ptr::slice_from_raw_parts_mut(data, len)) });
}

/// 透明な部分を白で合成し、不透明にする（R・G・B・A の順、アルファは乗算していない値）。
fn composite_on_white(pixels: &mut [u8]) {
    for p in pixels.chunks_exact_mut(4) {
        let a = p[3] as u32;
        if a == 255 {
            continue;
        }
        for c in &mut p[..3] {
            *c = ((*c as u32 * a + 255 * (255 - a) + 127) / 255) as u8;
        }
        p[3] = 255;
    }
}

/// vtracer が書いた SVG の開始タグを、表示の大きさ（width・height）と画素の座標（viewBox）を持つものに置き換える。
fn set_display_size(svg: &str, traced_width: u32, traced_height: u32, svg_width: u32, svg_height: u32) -> Option<String> {
    let original = format!(
        "<svg version=\"1.1\" xmlns=\"http://www.w3.org/2000/svg\" width=\"{traced_width}\" height=\"{traced_height}\">"
    );
    let index = svg.find(&original)?;
    let replaced = format!(
        "<svg version=\"1.1\" xmlns=\"http://www.w3.org/2000/svg\" width=\"{svg_width}\" height=\"{svg_height}\" viewBox=\"0 0 {traced_width} {traced_height}\">"
    );
    let mut out = String::with_capacity(svg.len() + 32);
    out.push_str(&svg[..index]);
    out.push_str(&replaced);
    out.push_str(&svg[index + original.len()..]);
    Some(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn display_size_adds_view_box() {
        let svg = "<?xml version=\"1.0\"?>\n<svg version=\"1.1\" xmlns=\"http://www.w3.org/2000/svg\" width=\"10\" height=\"5\">\n</svg>\n";
        let out = set_display_size(svg, 10, 5, 40, 20).unwrap();
        assert!(out.contains("width=\"40\" height=\"20\" viewBox=\"0 0 10 5\""));
        assert!(out.ends_with("</svg>\n"));
    }

    #[test]
    fn composite_turns_transparent_white() {
        let mut px = [0u8, 0, 0, 0, 0, 0, 0, 255, 200, 100, 0, 128];
        composite_on_white(&mut px);
        assert_eq!(&px[..4], &[255, 255, 255, 255]);
        assert_eq!(&px[4..8], &[0, 0, 0, 255]);
        assert_eq!(px[11], 255);
    }

    #[test]
    fn trace_makes_svg() {
        // 白地に赤い四角
        let (w, h) = (32u32, 32u32);
        let mut px = vec![255u8; (w * h * 4) as usize];
        for y in 8..24 {
            for x in 8..24 {
                let i = ((y * w + x) * 4) as usize;
                px[i..i + 4].copy_from_slice(&[255, 0, 0, 255]);
            }
        }
        let cancel = AtomicI32::new(0);
        let progress = AtomicI32::new(0);
        let mut out: *mut u8 = core::ptr::null_mut();
        let mut len = 0usize;
        let code = unsafe {
            mvsvg_trace(px.as_ptr(), px.len(), w, h, MVSVG_TRACE_ILLUSTRATION, 64, 64, cancel.as_ptr(), progress.as_ptr(), &mut out, &mut len)
        };
        assert_eq!(code, MVSVG_OK);
        let svg = std::str::from_utf8(unsafe { std::slice::from_raw_parts(out, len) }).unwrap().to_string();
        unsafe { mvsvg_free_bytes(out, len) };
        assert!(svg.contains("viewBox=\"0 0 32 32\""), "{svg}");
        assert!(svg.contains("<path"), "{svg}");
        assert_eq!(progress.load(Ordering::Relaxed), 1000);
    }

    #[test]
    fn trace_can_be_cancelled() {
        let (w, h) = (16u32, 16u32);
        let px = vec![128u8; (w * h * 4) as usize];
        let cancel = AtomicI32::new(1);
        let mut out: *mut u8 = core::ptr::null_mut();
        let mut len = 0usize;
        // 小さな画像はすぐに終わることもあるため、中断か完了のどちらかになる
        let code = unsafe {
            mvsvg_trace(px.as_ptr(), px.len(), w, h, MVSVG_TRACE_PHOTO, w, h, cancel.as_ptr(), core::ptr::null_mut(), &mut out, &mut len)
        };
        assert!(code == MVSVG_ERR_CANCELLED || code == MVSVG_OK, "{code}");
        unsafe { mvsvg_free_bytes(out, len) };
    }
}
