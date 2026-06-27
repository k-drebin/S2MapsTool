// Central logger for the S2Bridge package. All Debug.Log* calls in the
// importer route through here so the Console can be kept clean during
// normal use; opt-in file logging captures everything for debugging.
//
// Behaviour:
//   - Info    : never to Console; to file only when toggle is on.
//   - Warning : never to Console; to file only when toggle is on.
//   - Error   : always to Console; to file when toggle is on.
//
// File location: <UnityProject>/Logs/S2Bridge/s2bridge.log
// Toggle: EditorPrefs key "S2Bridge.FileLogs" (set from the Settings tab).

using System;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace S2Bridge
{
    public static class S2Log
    {
        private const string FileLogsPref = "S2Bridge.FileLogs";
        private const string LogSubdir    = "Logs/S2Bridge";
        private const string LogFileName  = "s2bridge.log";
        private const string LinePrefix   = "[S2 Bridge] ";

        public static bool FileLoggingEnabled
        {
            get => EditorPrefs.GetBool(FileLogsPref, false);
            set => EditorPrefs.SetBool(FileLogsPref, value);
        }

        public static string LogFilePath
        {
            get
            {
                string projectRoot = Path.GetDirectoryName(Application.dataPath) ?? "";
                return Path.Combine(projectRoot, LogSubdir, LogFileName)
                           .Replace('/', Path.DirectorySeparatorChar);
            }
        }

        public static void Info(string msg)    => Write("INFO",  msg, console: false);
        public static void Warning(string msg) => Write("WARN",  msg, console: false);
        public static void Error(string msg)   => Write("ERROR", msg, console: true);

        public static void OpenLogFolder()
        {
            string folder = Path.GetDirectoryName(LogFilePath) ?? "";
            try
            {
                Directory.CreateDirectory(folder);
                EditorUtility.RevealInFinder(folder);
            }
            catch (Exception)
            {
                // Reveal can fail on some Windows configurations; not worth
                // surfacing — user can navigate to the path manually.
            }
        }

        private static void Write(string level, string msg, bool console)
        {
            if (FileLoggingEnabled) AppendToFile(level, msg);
            if (!console) return;

            string line = LinePrefix + msg;
            switch (level)
            {
                case "ERROR": Debug.LogError(line);   break;
                case "WARN":  Debug.LogWarning(line); break;
                default:      Debug.Log(line);        break;
            }
        }

        private static void AppendToFile(string level, string msg)
        {
            try
            {
                string path = LogFilePath;
                string dir  = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{level}] {msg}\n";
                File.AppendAllText(path, line);
            }
            catch (Exception)
            {
                // Logging must never throw — silently drop the line if the
                // file can't be opened (read-only project, locked log,
                // path-too-long, etc.).
            }
        }
    }
}
