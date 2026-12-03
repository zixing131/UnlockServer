using System;
using System.IO;
using System.Threading;

namespace UnlockServer.Services
{
    internal sealed class ConfigurationFiles
    {
        private readonly string _ini;
        private readonly string _devices;
        private readonly string _iniStage;
        private readonly string _devicesStage;
        private readonly string _devicesBackup;
        private readonly string _restoreStage;
        private readonly string _pending;

        public ConfigurationFiles(string ini, string devices)
        {
            _ini = ini;
            _devices = devices;
            _iniStage = ini + ".next";
            _devicesStage = devices + ".next";
            _devicesBackup = devices + ".previous";
            _restoreStage = devices + ".restore";
            _pending = ini + ".pending";
        }

        public FileStream Open(bool readOnlyAllowed = false)
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    return new FileStream(_ini + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (UnauthorizedAccessException) when (readOnlyAllowed && !File.Exists(_pending))
                {
                    return null;
                }
                catch (IOException ex) when (readOnlyAllowed && (ex.HResult & 0xffff) == 32 && attempt < 40)
                {
                    Thread.Sleep(25);
                }
            }
        }

        public bool Save(Func<string, bool> writeIni, Action<string> writeDevices)
        {
            Recover();
            if (IsReadOnly(_ini) || IsReadOnly(_devices)) return false;
            try
            {
                if (File.Exists(_ini))
                    File.Copy(_ini, _iniStage);
                if (!writeIni(_iniStage)) return false;
                using (var stream = new FileStream(_iniStage, FileMode.Open, FileAccess.Write, FileShare.None))
                    stream.Flush(true);
                writeDevices(_devicesStage);

                using (var marker = new FileStream(_pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    marker.Flush(true);
                Publish(_devicesStage, _devices, _devicesBackup);
                // Consuming the INI stage is the commit point. The marker lets the next
                // process recover if publication stops between the two replacements.
                Publish(_iniStage, _ini);
                return true;
            }
            finally
            {
                Recover();
            }
        }

        public void Recover()
        {
            if (File.Exists(_pending))
            {
                if (File.Exists(_iniStage) && !File.Exists(_devicesStage))
                {
                    if (File.Exists(_devicesBackup))
                    {
                        File.Copy(_devicesBackup, _restoreStage, true);
                        Publish(_restoreStage, _devices);
                    }
                    else
                    {
                        File.Delete(_devices);
                    }
                }
                File.Delete(_pending);
            }

            DeleteStage(_iniStage);
            DeleteStage(_devicesStage);
            DeleteStage(_devicesBackup);
            DeleteStage(_restoreStage);
        }

        private static bool IsReadOnly(string path)
            => File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0;

        private static void DeleteStage(string path)
        {
            if (File.Exists(path))
                File.Delete(path);
        }

        private static void Publish(string staged, string destination, string backup = null)
        {
            if (File.Exists(destination))
                File.Replace(staged, destination, backup);
            else
                File.Move(staged, destination);
        }
    }
}
