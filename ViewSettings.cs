using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace IntercomRecorder
{
    // Filters and periods chosen in the pages, so that they are set again after a restart.
    // A small text file next to the other data; errors only lose the remembered choice.
    internal sealed class ViewSettings
    {
        private readonly string path;
        private readonly Dictionary<string, string> values = new Dictionary<string, string>();
        private readonly object gate = new object();

        public ViewSettings(string folder)
        {
            path = Path.Combine(folder ?? AppPaths.DataRoot, "ansicht.txt");
            try
            {
                if (File.Exists(path))
                    foreach (string line in File.ReadAllLines(path, Encoding.UTF8))
                    {
                        int tab = line.IndexOf('\t');
                        if (tab > 0) values[line.Substring(0, tab)] = line.Substring(tab + 1);
                    }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public string Get(string key, string fallback = null)
        {
            lock (gate)
            {
                string value;
                return values.TryGetValue(key, out value) ? value : fallback;
            }
        }

        public int GetInt(string key, int fallback)
        {
            int value;
            return Int32.TryParse(Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) ? value : fallback;
        }

        public bool GetBool(string key, bool fallback)
        {
            string value = Get(key);
            return value == null ? fallback : value == "1";
        }

        public DateTime? GetDate(string key)
        {
            DateTime value;
            return DateTime.TryParseExact(Get(key) ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out value)
                ? (DateTime?)value : null;
        }

        public void Set(string key, object value)
        {
            string text = value == null ? "" : value is bool ? ((bool)value ? "1" : "0")
                : value is DateTime ? ((DateTime)value).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : Convert.ToString(value, CultureInfo.InvariantCulture);
            text = text.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
            string content;
            lock (gate)
            {
                string old;
                if (values.TryGetValue(key, out old) && old == text) return;
                values[key] = text;
                content = String.Join("\n", values.OrderBy(v => v.Key).Select(v => v.Key + "\t" + v.Value)) + "\n";
            }
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, content, new UTF8Encoding(false));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        // The period picker of a page: preset and own range.
        public void Restore(PeriodPicker picker, string prefix, int fallback)
        {
            picker.Restore(GetInt(prefix + ".zeitraum", fallback), GetDate(prefix + ".von"), GetDate(prefix + ".bis"));
        }

        public void Remember(PeriodPicker picker, string prefix)
        {
            Set(prefix + ".zeitraum", picker.Preset);
            Set(prefix + ".von", picker.CustomFrom);
            Set(prefix + ".bis", picker.CustomTo);
        }
    }
}
