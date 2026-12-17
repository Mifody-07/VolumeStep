using System;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace VolumeStep
{
    static class Log
    {
        static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VolumeStep");
        static readonly string PathName = Path.Combine(Folder, "VolumeStep.log");
        static string previous;
        static DateTime last;
        public static void Error(Exception e) { Write(e.ToString()); }
        public static void Write(string message)
        {
            try
            {
                if (message == previous && (DateTime.Now - last).TotalSeconds < 60) return;
                previous = message;
                last = DateTime.Now;
                Directory.CreateDirectory(Folder);
                if (File.Exists(PathName) && new FileInfo(PathName).Length >= 262144)
                {
                    File.Delete(PathName + ".old");
                    File.Move(PathName, PathName + ".old");
                }
                File.AppendAllText(PathName, last.ToString("yyyy-MM-dd HH:mm:ss ") + message + Environment.NewLine);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    sealed class Settings
    {
        public int Volume = 20, Hardware = 100;
        public bool Mute;
        public static readonly string StateFile = Path.Combine(Application.StartupPath, "state.ini");
        public static Settings Load(string file)
        {
            var s = new Settings();
            if (!File.Exists(file)) return s;
            s.Hardware = 50;
            bool section = false;
            foreach (string line in File.ReadAllLines(file))
            {
                string text = line.Trim().ToLowerInvariant();
                if (text.StartsWith("[")) section = text == "[state]";
                if (!section) continue;
                string[] pair = text.Split('=');
                int val;
                if (pair.Length != 2 || !Int32.TryParse(pair[1], out val)) continue;
                switch (pair[0].Trim())
                {
                    case "volume": s.Volume = Math.Min(100, Math.Max(0, val)); break;
                    case "hardware": if (val >= 6 && val <= 100) s.Hardware = val; break;
                    case "mute": s.Mute = val == 1; break;
                }
            }
            return s;
        }

        public void Save(string file)
        {
            string content = String.Format("[state]\r\nvolume={0}\r\nmute={1}\r\nhardware={2}\r\n", Volume, Mute ? 1 : 0, Hardware);
            string temp = file + ".tmp";
            File.WriteAllText(temp, content, Encoding.Unicode);
            if (File.Exists(file)) File.Replace(temp, file, null);
            else File.Move(temp, file);
        }
    }

    static class Startup
    {
        static readonly string LinkPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "volume_step.lnk");
        static readonly string Legacy = Path.Combine(Application.StartupPath, "volume_step.ahk");
        static dynamic Link()
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
            return shell.CreateShortcut(LinkPath);
        }
        static bool Same(string a, string b) { return String.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
        public static bool Enabled
        {
            get { return File.Exists(LinkPath) && Same(Link().TargetPath, Application.ExecutablePath); }
        }
        public static void Toggle()
        {
            dynamic link = Link();
            if (File.Exists(LinkPath))
            {
                string target = link.TargetPath, args = link.Arguments;
                if (Same(target, Application.ExecutablePath)) { File.Delete(LinkPath); return; }
                if (!Same(target, Legacy) && !(Path.GetFileName(target).StartsWith("AutoHotkey",
                    StringComparison.OrdinalIgnoreCase) && Same(args.Trim(' ', '"'), Legacy)))
                    throw new IOException("Ярлык volume_step.lnk принадлежит другой программе.");
            }
            link.TargetPath = Application.ExecutablePath;
            link.WorkingDirectory = Application.StartupPath;
            link.Arguments = "";
            link.Description = "VolumeStep";
            link.IconLocation = Application.ExecutablePath + ",0";
            link.Save();
        }
    }
}
