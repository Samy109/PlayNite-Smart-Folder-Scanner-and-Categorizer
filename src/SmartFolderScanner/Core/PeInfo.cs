using System;
using System.Diagnostics;
using System.IO;

namespace SmartFolderScanner.Core
{
    public enum PeSubsystem
    {
        Unknown,
        Gui,
        Console
    }

    /// <summary>Just enough of the PE header and version resource to tell a game from a tool.</summary>
    public sealed class PeInfo
    {
        public bool IsValidPe { get; private set; }
        public bool Is64Bit { get; private set; }
        public PeSubsystem Subsystem { get; private set; }
        public string ProductName { get; private set; } = "";
        public string FileDescription { get; private set; } = "";
        public string CompanyName { get; private set; } = "";

        public static PeInfo Read(string path)
        {
            var info = new PeInfo();
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var br = new BinaryReader(fs))
                {
                    if (fs.Length >= 0x40 && br.ReadUInt16() == 0x5A4D) // MZ
                    {
                        fs.Position = 0x3C;
                        var peOffset = br.ReadInt32();
                        if (peOffset > 0 && peOffset + 0x5C < fs.Length)
                        {
                            fs.Position = peOffset;
                            if (br.ReadUInt32() == 0x00004550) // PE\0\0
                            {
                                var machine = br.ReadUInt16();
                                info.Is64Bit = machine == 0x8664 || machine == 0xAA64;
                                fs.Position = peOffset + 24 + 68; // optional header -> Subsystem (same offset for PE32 and PE32+)
                                var subsystem = br.ReadUInt16();
                                info.Subsystem = subsystem == 2 ? PeSubsystem.Gui : subsystem == 3 ? PeSubsystem.Console : PeSubsystem.Unknown;
                                info.IsValidPe = true;
                            }
                        }
                    }
                }
            }
            catch (Exception)
            {
                // unreadable / locked / not a PE: treat as unknown
            }

            try
            {
                var v = FileVersionInfo.GetVersionInfo(path);
                info.ProductName = (v.ProductName ?? "").Trim();
                info.FileDescription = (v.FileDescription ?? "").Trim();
                info.CompanyName = (v.CompanyName ?? "").Trim();
            }
            catch (Exception)
            {
            }

            return info;
        }
    }
}
