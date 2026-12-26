using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Serialization;
using Microsoft.Win32;

namespace IntercomRecorder
{
    public sealed class CameraConfig
    {
        public bool Enabled { get; set; }
        public string Id { get; set; }
        public string Name { get; set; }
        public string SourceType { get; set; }
        public string Url { get; set; }
        public string UsbVideoId { get; set; }
        public string UsbVideoName { get; set; }
        public string UsbAudioId { get; set; }
        public string UsbAudioName { get; set; }
        public string Username { get; set; }
        public string ProtectedPassword { get; set; }
        public bool ShouldSerializeProtectedPassword() { return false; } // legacy XML migration only
        [XmlIgnore] public string Password { get; set; }
        public bool AllowCameraCertificate { get; set; }
        public string Folder { get; set; }
        public bool MotionOnly { get; set; }
        public int SensitivityPercent { get; set; }
        public int FramesPerSecond { get; set; }
        public int SegmentMinutes { get; set; }
        public int ReconnectSeconds { get; set; }
        public int PrerollSeconds { get; set; }
        public int PostrollSeconds { get; set; }
        public int RetentionDays { get; set; }
        public bool SaveMotionImages { get; set; }
        public string MotionImageFolder { get; set; }
        public int MotionImageCooldownSeconds { get; set; }
        public bool FtpEnabled { get; set; }
        public bool FtpDeleteOldImages { get; set; }
        public string FtpHost { get; set; }
        public int FtpPort { get; set; }
        public bool FtpUseTls { get; set; }
        public string FtpUsername { get; set; }
        public string FtpProtectedPassword { get; set; }
        public bool ShouldSerializeFtpProtectedPassword() { return false; } // legacy XML migration only
        [XmlIgnore] public string FtpPassword { get; set; }
        public string FtpRemoteFolder { get; set; }
        public string DetectionMode { get; set; }
        public int AiConfidencePercent { get; set; }
        public bool EmailOnMotion { get; set; }
        public bool EmailOnPerson { get; set; }
        public bool EmailOnVehicle { get; set; }
        public bool EmailOnKnownVehicle { get; set; }
        public bool EmailOnUnknownVehicle { get; set; }
        public bool EmailOnHighActivity { get; set; }
        public int HighActivityThresholdPercent { get; set; }
        public int ActivityWindowMinutes { get; set; }
        public bool AutoLearn { get; set; }
        public int IdentifyDelaySeconds { get; set; }
        public string ArrivalDirection { get; set; }
        public bool DoorBirdUseRtsp { get; set; }
        public bool DoorBirdRingEvents { get; set; }
        public bool DoorBirdMotionTrigger { get; set; }
        public bool EmailOnDoorbell { get; set; }
        public bool EmailOnLongDwell { get; set; }
        public int DwellWindowHours { get; set; }
        public int DwellThresholdPercent { get; set; }
        public List<KnownVehicle> KnownVehicles { get; set; }
        public List<ExcludedArea> ExcludedAreas { get; set; }

        public CameraConfig()
        {
            Id = Guid.NewGuid().ToString("N");
            Enabled = true;
            Name = "Neue Kamera";
            SourceType = "MJPEG";
            Url = "";
            UsbVideoId = "";
            UsbVideoName = "";
            UsbAudioId = "";
            UsbAudioName = "";
            Username = "";
            Password = "";
            Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                "Intercom-Aufnahmen", Id.Substring(0, 8));
            MotionOnly = true;
            SensitivityPercent = 6;
            FramesPerSecond = 10;
            SegmentMinutes = 10;
            ReconnectSeconds = 5;
            PrerollSeconds = 5;
            PostrollSeconds = 15;
            RetentionDays = 30;
            MotionImageFolder = "";
            MotionImageCooldownSeconds = 5;
            FtpHost = "";
            FtpPort = 21;
            FtpUseTls = true;
            FtpUsername = "";
            FtpPassword = "";
            FtpRemoteFolder = "";
            DetectionMode = "Personen und Fahrzeuge";
            AiConfidencePercent = 55;
            HighActivityThresholdPercent = 25;
            ActivityWindowMinutes = 60;
            AutoLearn = true;
            IdentifyDelaySeconds = 3;
            ArrivalDirection = ArrivalDirections.Automatic;
            DoorBirdUseRtsp = true;
            DoorBirdRingEvents = true;
            EmailOnDoorbell = true;
            DwellWindowHours = 24;
            DwellThresholdPercent = 50;
            KnownVehicles = new List<KnownVehicle>();
            ExcludedAreas = new List<ExcludedArea>();
        }

        public override string ToString() { return Name; }
    }

    public sealed class KnownVehicle
    {
        public string Name { get; set; }
        public string Plate { get; set; }
        public string Fingerprint { get; set; }
        public string Appearance { get; set; }
        public override string ToString() { return Name + (String.IsNullOrWhiteSpace(Plate) ? "" : " (" + Plate + ")"); }
    }

    internal static class ArrivalDirections
    {
        public const string Automatic = "Automatisch";
        public static readonly string[] All = { Automatic, "Auf die Kamera zu", "Von der Kamera weg",
            "Nach links", "Nach rechts", "Nach oben", "Nach unten" };
    }

    public sealed class EmailConfig
    {
        public bool Enabled { get; set; }
        public string Provider { get; set; }
        public string Host { get; set; }
        public int Port { get; set; }
        public bool UseTls { get; set; }
        public string Username { get; set; }
        public string ProtectedPassword { get; set; }
        public bool ShouldSerializeProtectedPassword() { return false; } // legacy XML migration only
        [XmlIgnore] public string Password { get; set; }
        public string Sender { get; set; }
        public string Recipient { get; set; }
        public int CooldownMinutes { get; set; }
        public int OfflineAlertMinutes { get; set; }
        public EmailConfig() { Provider = "SMTP"; Port = 587; UseTls = true; CooldownMinutes = 10; OfflineAlertMinutes = 10; }
    }

    public sealed class AppConfig
    {
        public bool StartWithWindows { get; set; }
        public List<CameraConfig> Cameras { get; set; }
        public EmailConfig Email { get; set; }
        // Event archive for later review (also by Claude): pictures, clips and descriptions.
        public bool ArchiveEnabled { get; set; }
        public string ArchiveFolder { get; set; }
        public int ArchiveDays { get; set; }
        public bool ArchiveClips { get; set; }

        public AppConfig()
        {
            StartWithWindows = true;
            Cameras = new List<CameraConfig>();
            Email = new EmailConfig();
            ArchiveEnabled = true;
            ArchiveFolder = DefaultArchiveFolder;
            ArchiveDays = 60;
            ArchiveClips = true;
        }

        public static string DefaultArchiveFolder
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Kamera-Ereignisarchiv"); }
        }
    }

    internal static class ConfigStore
    {
        private static readonly byte[] entropy = Encoding.UTF8.GetBytes("IntercomRecorder.camera.password.v2");
        internal static string TestPath { get; set; }
        public static string PathName
        {
            get { return TestPath ?? Path.Combine(AppPaths.DataRoot, "cameras.xml"); }
        }

        public static string BackupPathName { get { return PathName + ".bak"; } }

        // Set when the main file was unreadable and the backup copy was used instead.
        public static string LoadWarning { get; private set; }

        private static AppConfig Read(string path)
        {
            using (FileStream file = File.OpenRead(path))
                return (AppConfig)new XmlSerializer(typeof(AppConfig)).Deserialize(file);
        }

        public static AppConfig Load()
        {
            LoadWarning = null;
            if (!File.Exists(PathName) && !File.Exists(BackupPathName)) return MigrateOldSettings();
            AppConfig config;
            bool restored = false;
            try
            {
                if (!File.Exists(PathName)) throw new FileNotFoundException("cameras.xml fehlt.");
                config = Read(PathName);
            }
            catch (Exception ex)
            {
                if (!(ex is InvalidOperationException) && !(ex is System.Xml.XmlException) &&
                    !(ex is FileNotFoundException)) throw;
                if (!File.Exists(BackupPathName)) throw new InvalidDataException(
                    "Die Einstellungsdatei ist beschädigt und es gibt keine Sicherungskopie: " + ex.Message, ex);
                config = Read(BackupPathName);
                string damaged = PathName + ".defekt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                try { if (File.Exists(PathName)) File.Copy(PathName, damaged, true); }
                catch (IOException) { }
                LoadWarning = "Die Einstellungsdatei war beschädigt. Die letzte Sicherungskopie wurde geladen" +
                    (File.Exists(damaged) ? "; die beschädigte Datei liegt als " + Path.GetFileName(damaged) + " vor." : ".");
                restored = true;
            }
            if (config.Cameras == null) config.Cameras = new List<CameraConfig>();
            if (config.Email == null) config.Email = new EmailConfig();
            if (String.IsNullOrEmpty(config.Email.Provider)) config.Email.Provider = "SMTP";
            bool legacy = !String.IsNullOrEmpty(config.Email.ProtectedPassword);
            config.Email.Password = LoadPassword(CredentialVault.Email,
                config.Email.Username, config.Email.ProtectedPassword);
            config.Email.ProtectedPassword = null;
            foreach (CameraConfig camera in config.Cameras)
            {
                if (camera.Id == null) camera.Id = Guid.NewGuid().ToString("N");
                legacy |= !String.IsNullOrEmpty(camera.ProtectedPassword) ||
                    !String.IsNullOrEmpty(camera.FtpProtectedPassword);
                camera.Password = LoadPassword(CredentialVault.Camera(camera.Id),
                    camera.Username, camera.ProtectedPassword);
                camera.FtpPassword = LoadPassword(CredentialVault.Ftp(camera.Id),
                    camera.FtpUsername, camera.FtpProtectedPassword);
                legacy |= ExtractUrlCredentials(camera);
                camera.ProtectedPassword = null;
                camera.FtpProtectedPassword = null;
                if (camera.FtpPort < 1 || camera.FtpPort > 65535) camera.FtpPort = 21;
                if (camera.ReconnectSeconds < 1 || camera.ReconnectSeconds > 3600)
                    camera.ReconnectSeconds = 5;
                if (camera.KnownVehicles == null) camera.KnownVehicles = new List<KnownVehicle>();
                if (camera.ExcludedAreas == null) camera.ExcludedAreas = new List<ExcludedArea>();
                if (String.IsNullOrEmpty(camera.DetectionMode)) camera.DetectionMode = "Pixelbewegung";
                if (camera.HighActivityThresholdPercent <= 0)
                    camera.HighActivityThresholdPercent = 25;
                if (camera.ActivityWindowMinutes <= 0)
                    camera.ActivityWindowMinutes = 60;
                if (camera.IdentifyDelaySeconds < 0 || camera.IdentifyDelaySeconds > 60)
                    camera.IdentifyDelaySeconds = 3;
                if (camera.DwellWindowHours <= 0) camera.DwellWindowHours = 24;
                if (camera.DwellThresholdPercent <= 0) camera.DwellThresholdPercent = 50;
                if (Array.IndexOf(ArrivalDirections.All, camera.ArrivalDirection) < 0)
                    camera.ArrivalDirection = ArrivalDirections.Automatic;
            }
            if (config.Email.OfflineAlertMinutes < 0) config.Email.OfflineAlertMinutes = 10;
            if (String.IsNullOrWhiteSpace(config.ArchiveFolder)) config.ArchiveFolder = AppConfig.DefaultArchiveFolder;
            if (config.ArchiveDays < 0) config.ArchiveDays = 60;
            // Saved only after the passwords were read: saving empty passwords would remove them.
            if (legacy || restored) Save(config);
            return config;
        }

        public static void Save(AppConfig config)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PathName));
            foreach (CameraConfig camera in config.Cameras)
            {
                ExtractUrlCredentials(camera);
                CredentialVault.Write(CredentialVault.Camera(camera.Id), camera.Username, camera.Password);
                CredentialVault.Write(CredentialVault.Ftp(camera.Id), camera.FtpUsername, camera.FtpPassword);
                camera.ProtectedPassword = null;
                camera.FtpProtectedPassword = null;
            }
            CredentialVault.Write(CredentialVault.Email, config.Email.Username, config.Email.Password);
            config.Email.ProtectedPassword = null;
            string temporary = PathName + ".new";
            using (FileStream file = new FileStream(temporary, FileMode.Create, FileAccess.Write))
                new XmlSerializer(typeof(AppConfig)).Serialize(file, config);
            if (File.Exists(PathName))
            {
                // The previous version becomes the backup copy used if the main file is damaged.
                try { File.Replace(temporary, PathName, BackupPathName); }
                catch (Exception ex)
                {
                    if (!(ex is IOException) && !(ex is UnauthorizedAccessException)) throw;
                    try { File.Copy(PathName, BackupPathName, true); }
                    catch (IOException) { }
                    File.Copy(temporary, PathName, true);
                    File.Delete(temporary);
                }
            }
            else File.Move(temporary, PathName);
        }

        private static string LoadPassword(string target, string user, string protectedLegacy)
        {
            string stored = CredentialVault.Read(target);
            if (stored != null) return stored;
            if (String.IsNullOrEmpty(protectedLegacy)) return "";
            string migrated = Unprotect(protectedLegacy);
            CredentialVault.Write(target, user, migrated);
            return migrated;
        }

        private static bool ExtractUrlCredentials(CameraConfig camera)
        {
            Uri address;
            if (!Uri.TryCreate(camera.Url, UriKind.Absolute, out address) ||
                String.IsNullOrEmpty(address.UserInfo)) return false;
            string[] parts = address.UserInfo.Split(new[] { ':' }, 2);
            if (String.IsNullOrEmpty(camera.Username))
                camera.Username = Uri.UnescapeDataString(parts[0]);
            if (parts.Length == 2 && String.IsNullOrEmpty(camera.Password))
                camera.Password = Uri.UnescapeDataString(parts[1]);
            UriBuilder clean = new UriBuilder(address) { UserName = "", Password = "" };
            camera.Url = clean.Uri.AbsoluteUri;
            return true;
        }

        private static string Unprotect(string value)
        {
            if (String.IsNullOrEmpty(value)) return "";
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(
                Convert.FromBase64String(value), entropy, DataProtectionScope.CurrentUser)); }
            catch (Exception ex)
            {
                if (!(ex is CryptographicException) && !(ex is FormatException)) throw;
                throw new InvalidDataException(
                    "Ein altes Passwort konnte nicht in den Windows-Tresor übernommen werden.", ex);
            }
        }

        private static AppConfig MigrateOldSettings()
        {
            AppConfig config = new AppConfig();
            CameraConfig camera = new CameraConfig();
            camera.Name = "Loxone Intercom";
            camera.Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                "Intercom-Aufnahmen");
            camera.Url = "https://<IP-der-Intercom>/mjpg/video.mjpg";
            string oldPath = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(PathName), "settings.txt");
            bool oldUrlHadCredentials = false;
            if (File.Exists(oldPath))
            {
                string[] values = File.ReadAllLines(oldPath, Encoding.UTF8);
                if (values.Length >= 10)
                {
                    for (int i = 0; i < values.Length; i++) values[i] = Uri.UnescapeDataString(values[i]);
                    camera.Url = values[0];
                    camera.Username = values[1];
                    camera.Folder = values[2];
                    camera.MotionOnly = values[3] == "0";
                    camera.SensitivityPercent = new int[] { 3, 6, 12 }[Math.Max(0, Math.Min(2, Int32.Parse(values[4])))];
                    camera.FramesPerSecond = new int[] { 5, 10, 15, 25 }[Math.Max(0, Math.Min(3, Int32.Parse(values[5])))];
                    camera.SegmentMinutes = Int32.Parse(values[6]);
                    camera.PrerollSeconds = Int32.Parse(values[7]);
                    camera.PostrollSeconds = Int32.Parse(values[8]);
                    camera.AllowCameraCertificate = values[9] == "1";
                    oldUrlHadCredentials = ExtractUrlCredentials(camera);
                }
            }
            config.Cameras.Add(camera);
            if (oldUrlHadCredentials)
            {
                Save(config);
                File.Delete(oldPath);
            }
            return config;
        }

        public static void ApplyStartup(bool enabled)
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run"))
            {
                if (enabled)
                    key.SetValue("IntercomRecorder", "\"" + System.IO.Path.Combine(
                        AppDomain.CurrentDomain.BaseDirectory, "IntercomRecorder.exe") + "\" --background");
                else
                    key.DeleteValue("IntercomRecorder", false);
            }
        }
    }
}
