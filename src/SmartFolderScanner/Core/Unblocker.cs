using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace SmartFolderScanner.Core
{
    /// <summary>
    /// Removes Windows' "Mark of the Web" (the Zone.Identifier alternate data stream that downloads carry) from every
    /// file in a game folder, which is what Explorer's "Unblock" does. Without it, Windows asks
    /// "Do you want to run this file?" when the game starts.
    /// </summary>
    public static class Unblocker
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeleteFileW(string path);

        private const int ErrorFileNotFound = 2;
        private const int ErrorPathNotFound = 3;

        public sealed class Result
        {
            public int FilesChecked;
            public int Unblocked;
            public int Failed;
        }

        public static Result UnblockFolder(string root)
        {
            var result = new Result();
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return result;

            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var dir = stack.Pop();
                string[] files, dirs;
                try
                {
                    files = Directory.GetFiles(dir);
                    dirs = Directory.GetDirectories(dir);
                }
                catch (Exception)
                {
                    continue;
                }

                foreach (var f in files)
                {
                    result.FilesChecked++;
                    // \\?\ prefix: long paths and no path parsing (the ':' of the stream name is otherwise rejected)
                    if (DeleteFileW(@"\\?\" + f + ":Zone.Identifier"))
                    {
                        result.Unblocked++;
                    }
                    else
                    {
                        var err = Marshal.GetLastWin32Error();
                        if (err != ErrorFileNotFound && err != ErrorPathNotFound) result.Failed++;
                    }
                }

                foreach (var d in dirs)
                {
                    try
                    {
                        if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0) continue; // don't follow junctions/symlinks
                    }
                    catch (Exception)
                    {
                        continue;
                    }

                    stack.Push(d);
                }
            }

            return result;
        }
    }
}
