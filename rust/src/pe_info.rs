//! Just enough of the PE header and version resource to tell a game from a tool.

use pelite::pe32::Pe as _;
use pelite::pe64::Pe as _;
use std::path::Path;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub enum PeSubsystem {
    #[default]
    Unknown,
    Gui,
    Console,
}

#[derive(Debug, Clone, Default)]
pub struct PeInfo {
    pub is_valid_pe: bool,
    pub is_64_bit: bool,
    pub subsystem: PeSubsystem,
    pub product_name: String,
    pub file_description: String,
    pub company_name: String,
}

fn le_u16(b: &[u8], at: usize) -> Option<u16> {
    Some(u16::from_le_bytes(b.get(at..at + 2)?.try_into().ok()?))
}

fn le_u32(b: &[u8], at: usize) -> Option<u32> {
    Some(u32::from_le_bytes(b.get(at..at + 4)?.try_into().ok()?))
}

/// Parses the headers from raw bytes (PE32 and PE32+ keep the subsystem at the same optional-header offset).
pub fn read_headers(bytes: &[u8]) -> Option<(bool, PeSubsystem)> {
    if bytes.len() < 0x40 || le_u16(bytes, 0)? != 0x5A4D {
        return None;
    }
    let pe_offset = le_u32(bytes, 0x3C)? as i32;
    if pe_offset <= 0 {
        return None;
    }
    let pe_offset = pe_offset as usize;
    if pe_offset + 0x5C >= bytes.len() || le_u32(bytes, pe_offset)? != 0x0000_4550 {
        return None;
    }
    let machine = le_u16(bytes, pe_offset + 4)?;
    let is_64 = machine == 0x8664 || machine == 0xAA64;
    let subsystem = match le_u16(bytes, pe_offset + 24 + 68)? {
        2 => PeSubsystem::Gui,
        3 => PeSubsystem::Console,
        _ => PeSubsystem::Unknown,
    };
    Some((is_64, subsystem))
}

impl PeInfo {
    pub fn read(path: &Path) -> PeInfo {
        let mut info = PeInfo::default();
        let Ok(bytes) = std::fs::read(path) else { return info };

        if let Some((is_64, subsystem)) = read_headers(&bytes) {
            info.is_valid_pe = true;
            info.is_64_bit = is_64;
            info.subsystem = subsystem;
        }
        if info.is_valid_pe {
            info.read_version_strings(&bytes);
        }
        info
    }

    fn read_version_strings(&mut self, bytes: &[u8]) {
        let resources = if self.is_64_bit {
            pelite::pe64::PeFile::from_bytes(bytes)
                .ok()
                .and_then(|pe| pe.resources().ok())
                .and_then(|r| r.version_info().ok())
        } else {
            pelite::pe32::PeFile::from_bytes(bytes)
                .ok()
                .and_then(|pe| pe.resources().ok())
                .and_then(|r| r.version_info().ok())
        };
        let Some(version) = resources else { return };

        let mut langs = version.translation().to_vec();
        if langs.is_empty() {
            return;
        }
        // Prefer English (like Windows' own API) but accept whatever language the file ships.
        langs.sort_by_key(|l| if l.lang_id == 0x0409 { 0 } else { 1 });
        let lang = langs[0];
        let get = |key: &str| version.value(lang, key).unwrap_or_default().trim().to_string();
        self.product_name = get("ProductName");
        self.file_description = get("FileDescription");
        self.company_name = get("CompanyName");
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn minimal_pe(machine: u16, subsystem: u16) -> Vec<u8> {
        let mut b = vec![0u8; 0x200];
        b[0] = b'M';
        b[1] = b'Z';
        b[0x3C..0x40].copy_from_slice(&0x80u32.to_le_bytes());
        b[0x80..0x84].copy_from_slice(&0x0000_4550u32.to_le_bytes());
        b[0x84..0x86].copy_from_slice(&machine.to_le_bytes());
        let sub = 0x80 + 24 + 68;
        b[sub..sub + 2].copy_from_slice(&subsystem.to_le_bytes());
        b
    }

    #[test]
    fn reads_bitness_and_subsystem() {
        assert_eq!(read_headers(&minimal_pe(0x8664, 2)), Some((true, PeSubsystem::Gui)));
        assert_eq!(read_headers(&minimal_pe(0x014C, 3)), Some((false, PeSubsystem::Console)));
        assert_eq!(read_headers(&minimal_pe(0xAA64, 9)), Some((true, PeSubsystem::Unknown)));
    }

    #[test]
    fn rejects_non_pe() {
        assert_eq!(read_headers(b"not a pe file at all, just text bytes.........."), None);
        assert_eq!(read_headers(&[]), None);
    }
}
