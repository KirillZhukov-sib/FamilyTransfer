using Newtonsoft.Json;
using System;
using System.IO;
using System.Text.Json.Serialization;
using System.Xml;

namespace FamilyTransfer
{
    public static class ExportSettings
    {
        private static readonly string SettingsDirectory =
            Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.ApplicationData),
                "RevitToMySQL");

        private static readonly string SettingsFile =
            Path.Combine(SettingsDirectory, "settings.json");

        public static bool AutoRunAfterSync { get; private set; }

        public static void Load()
        {
            try
            {
                if (!File.Exists(SettingsFile))
                {
                    AutoRunAfterSync = false;
                    return;
                }

                string json = File.ReadAllText(SettingsFile);

                SettingsModel settings =
                    JsonConvert.DeserializeObject<SettingsModel>(json);

                AutoRunAfterSync =
                    settings != null &&
                    settings.AutoRunAfterSync;
            }
            catch
            {
                AutoRunAfterSync = false;
            }
        }

        public static void SetAutoRunAfterSync(bool value)
        {
            AutoRunAfterSync = value;

            try
            {
                if (!Directory.Exists(SettingsDirectory))
                    Directory.CreateDirectory(SettingsDirectory);

                var settings = new SettingsModel
                {
                    AutoRunAfterSync = value
                };

                string json = JsonConvert.SerializeObject(settings,Newtonsoft.Json.Formatting.Indented);

                File.WriteAllText(SettingsFile, json);
            }
            catch (Exception ex)
            {
                App.Log("Ошибка сохранения настроек: " + ex);
            }
        }

        private class SettingsModel
        {
            public bool AutoRunAfterSync { get; set; }
        }
    }
}