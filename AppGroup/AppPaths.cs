using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace AppGroup {
    public static class AppPaths {
        // Local build ships as an installed copy: keep the data next to the user's existing %LocalAppData%\AppGroup
        // (portable mode would read config\ next to the exe and start from an empty group list).
        public static bool UsePortableMode = false;

        public static string BaseDataPath {
            get {
                string path;
                if (UsePortableMode) {
                    string exeDir = Path.GetDirectoryName(Environment.ProcessPath);
                    path = Path.Combine(exeDir, "config");
                }
                else {
                    // Environment.GetFolderPath can come back empty here (the known-folder lookup fails in some
                    // launch contexts), which would silently make the config path relative to the working directory.
                    string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    if (string.IsNullOrEmpty(local)) local = Environment.GetEnvironmentVariable("LOCALAPPDATA");
                    if (string.IsNullOrEmpty(local))
                        local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "Local");
                    path = Path.Combine(local, "AppGroup");
                }

                Directory.CreateDirectory(path);
                return path;
            }
        }

        // Writable extension data: settings.json, runtime markers/logs and extensions installed from an .agx.
        // The shipped Extension folder next to the exe is read-only once installed under Program Files.
        public static string ExtensionDataPath => Path.Combine(BaseDataPath, "Extension");
    }
}