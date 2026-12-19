//! The engine's one door for the Playnite extension: a C-callable function in `smart_folder_scanner.dll`.
//!
//! `sfs_call` takes a UTF-8 JSON array of command arguments (see [`crate::cli::handle`]) and returns a UTF-8 JSON
//! document that the caller releases with `sfs_free`. It never unwinds into the caller: a panic becomes an
//! `{"error": ...}` document.

use std::ffi::{c_char, CStr, CString};

/// # Safety
/// `request` must be null or a NUL-terminated string that stays valid for the call.
#[no_mangle]
pub unsafe extern "C" fn sfs_call(request: *const c_char) -> *mut c_char {
    let text = if request.is_null() { None } else { unsafe { CStr::from_ptr(request) }.to_str().ok().map(str::to_string) };
    let doc = match text {
        None => serde_json::json!({ "error": "bad request: not UTF-8 text" }),
        Some(t) => std::panic::catch_unwind(|| crate::cli::handle(&t)).unwrap_or_else(|_| serde_json::json!({ "error": "the engine failed unexpectedly" })),
    };
    CString::new(doc.to_string().replace('\0', " ")).map(CString::into_raw).unwrap_or(std::ptr::null_mut())
}

/// # Safety
/// `answer` must be null or a pointer returned by `sfs_call`, released once.
#[no_mangle]
pub unsafe extern "C" fn sfs_free(answer: *mut c_char) {
    if !answer.is_null() {
        drop(unsafe { CString::from_raw(answer) });
    }
}
