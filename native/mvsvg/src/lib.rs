//! メディアビューワーの SVG 描画用 DLL（mvsvg.dll）。
//!
//! resvg の上に、アプリ（C#）から呼ぶ最小限の入口を用意する。
//! - 処理はすべて大きなスタックを持つ専用のスレッドで行い、異常（panic）は join で受け止めてエラーの番号で返す。
//!   深い入れ子の SVG でスタックがあふれてアプリごと落ちることも防ぐ。
//! - 外部の画像（`<image href="...">`）は、SVG と同じフォルダからの相対的な場所だけを読む。
//!   絶対パス・ネットワーク上の場所（\\server\share）・URL は読まない（フォルダを見ただけで外へ接続しないため）。
//! - 文字の描画に使うフォントは、最初に必要になったときに一度だけ Windows のフォントを読み込む。

use std::os::windows::ffi::OsStringExt;
use std::sync::{Arc, OnceLock};

use resvg::tiny_skia;
use resvg::usvg::{self, fontdb, ImageHrefResolver, Options};

/// この DLL の入口の版。入口の形を変えたら上げる（アプリ側で一致を確かめる）。
const API_VERSION: u32 = 1;

/// 処理を行うスレッドのスタックの大きさ（深い入れ子の SVG に備える）。
const WORKER_STACK: usize = 256 * 1024 * 1024;

pub const MVSVG_OK: i32 = 0;
pub const MVSVG_ERR_ARGUMENT: i32 = 1;
pub const MVSVG_ERR_PARSE: i32 = 2;
pub const MVSVG_ERR_SIZE: i32 = 3;
pub const MVSVG_ERR_TOO_MANY_ELEMENTS: i32 = 4;
pub const MVSVG_ERR_SVGZ: i32 = 5;
pub const MVSVG_ERR_INTERNAL: i32 = 6;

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
