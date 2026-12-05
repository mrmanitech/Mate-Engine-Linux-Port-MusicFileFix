using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using UnityEngine;
using UnityEngine.Networking;
using Debug = UnityEngine.Debug;

namespace CustomDancePlayer
{
    public static class LocalMusicLibrary
    {
        public const string ConfigFileName = "music_folders.json";

        private static readonly HashSet<string> NativeExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mp3", ".ogg", ".wav", ".aiff", ".aif"
        };

        private static readonly HashSet<string> FfmpegExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".flac", ".m4a", ".opus", ".aac", ".wma", ".webm", ".alac"
        };

        private static bool ffmpegChecked;
        private static string ffmpegExecutable;
        private static string lastTempWavPath;

        [Serializable]
        private class FolderConfig
        {
            public List<string> folders = new List<string>();
        }

        public static string ConfigPath => Path.Combine(Application.persistentDataPath, ConfigFileName);
        public static string CacheDir => Path.Combine(Application.temporaryCachePath, "MusicCache");

        public static bool IsSupportedAudioExtension(string ext)
        {
            if (string.IsNullOrEmpty(ext)) return false;
            return NativeExtensions.Contains(ext) || FfmpegExtensions.Contains(ext);
        }

        public static bool NeedsFfmpeg(string ext)
        {
            return !string.IsNullOrEmpty(ext) && FfmpegExtensions.Contains(ext);
        }

        public static AudioType GetUnityAudioType(string ext)
        {
            if (string.IsNullOrEmpty(ext)) return AudioType.UNKNOWN;
            if (ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase)) return AudioType.MPEG;
            if (ext.Equals(".ogg", StringComparison.OrdinalIgnoreCase)) return AudioType.OGGVORBIS;
            if (ext.Equals(".wav", StringComparison.OrdinalIgnoreCase)) return AudioType.WAV;
            if (ext.Equals(".aiff", StringComparison.OrdinalIgnoreCase) || ext.Equals(".aif", StringComparison.OrdinalIgnoreCase)) return AudioType.AIFF;
            return AudioType.UNKNOWN;
        }

        public static List<string> LoadFolders()
        {
            var result = new List<string>();
            try
            {
                if (!File.Exists(ConfigPath)) return result;
                string json = File.ReadAllText(ConfigPath);
                if (string.IsNullOrWhiteSpace(json)) return result;
                var cfg = JsonUtility.FromJson<FolderConfig>(json);
                if (cfg != null && cfg.folders != null)
                {
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    for (int i = 0; i < cfg.folders.Count; i++)
                    {
                        string p = NormalizeFolder(cfg.folders[i]);
                        if (!string.IsNullOrEmpty(p) && Directory.Exists(p) && seen.Add(p))
                            result.Add(p);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[LocalMusicLibrary] Failed to load {ConfigPath}: {ex.Message}");
            }
            return result;
        }

        public static void SaveFolders(List<string> folders)
        {
            try
            {
                string dir = Path.GetDirectoryName(ConfigPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                var cfg = new FolderConfig();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                if (folders != null)
                {
                    for (int i = 0; i < folders.Count; i++)
                    {
                        string p = NormalizeFolder(folders[i]);
                        if (!string.IsNullOrEmpty(p) && seen.Add(p))
                            cfg.folders.Add(p);
                    }
                }
                File.WriteAllText(ConfigPath, JsonUtility.ToJson(cfg, true));
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[LocalMusicLibrary] Failed to save {ConfigPath}: {ex.Message}");
            }
        }

        public static List<string> AddFolder(string folderPath)
        {
            var folders = LoadFolders();
            string norm = NormalizeFolder(folderPath);
            if (!string.IsNullOrEmpty(norm) && Directory.Exists(norm))
            {
                bool exists = false;
                for (int i = 0; i < folders.Count; i++)
                {
                    if (string.Equals(folders[i], norm, StringComparison.Ordinal))
                    {
                        exists = true;
                        break;
                    }
                }
                if (!exists) folders.Add(norm);
                SaveFolders(folders);
            }
            return folders;
        }

        public static void ClearFolders()
        {
            SaveFolders(new List<string>());
        }

        public static string GetDefaultBrowseDirectory(List<string> currentFolders)
        {
            if (currentFolders != null && currentFolders.Count > 0)
            {
                string last = currentFolders[currentFolders.Count - 1];
                if (Directory.Exists(last)) return last;
            }
            string music = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
            if (!string.IsNullOrEmpty(music) && Directory.Exists(music)) return music;

            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home))
            {
                string homeMusic = Path.Combine(home, "Music");
                if (Directory.Exists(homeMusic)) return homeMusic;
                if (Directory.Exists(home)) return home;
            }
            return "";
        }

        public static List<string> ScanAudioFiles(List<string> folders)
        {
            var files = new List<string>();
            if (folders == null || folders.Count == 0) return files;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < folders.Count; i++)
            {
                string root = folders[i];
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
                SafeCollectAudioFiles(root, files, seen, 0);
            }
            return files;
        }

        private static void SafeCollectAudioFiles(string dir, List<string> results, HashSet<string> seen, int depth)
        {
            if (depth > 16) return;

            try
            {
                var entries = Directory.GetFiles(dir);
                for (int i = 0; i < entries.Length; i++)
                {
                    string f = entries[i];
                    string ext = Path.GetExtension(f);
                    if (IsSupportedAudioExtension(ext) && seen.Add(f))
                        results.Add(f);
                }
            }
            catch { }

            try
            {
                var subdirs = Directory.GetDirectories(dir);
                for (int i = 0; i < subdirs.Length; i++)
                {
                    string sub = subdirs[i];
                    string name = Path.GetFileName(sub);
                    if (string.IsNullOrEmpty(name) || name.StartsWith(".")) continue;
                    SafeCollectAudioFiles(sub, results, seen, depth + 1);
                }
            }
            catch { }
        }

        public static string ResolveFfmpegPath()
        {
            if (ffmpegChecked) return ffmpegExecutable;
            ffmpegChecked = true;

            string[] candidates = { "/usr/bin/ffmpeg", "/usr/local/bin/ffmpeg", "ffmpeg" };
            for (int i = 0; i < candidates.Length; i++)
            {
                string cand = candidates[i];
                if (Path.IsPathRooted(cand))
                {
                    if (File.Exists(cand))
                    {
                        ffmpegExecutable = cand;
                        return ffmpegExecutable;
                    }
                }
                else
                {
                    try
                    {
                        var psi = new ProcessStartInfo
                        {
                            FileName = cand,
                            Arguments = "-version",
                            UseShellExecute = false,
                            CreateNoWindow = true
                        };
                        using (var p = Process.Start(psi))
                        {
                            if (p != null && p.WaitForExit(2000) && p.ExitCode == 0)
                            {
                                ffmpegExecutable = cand;
                                return ffmpegExecutable;
                            }
                        }
                    }
                    catch { }
                }
            }

            ffmpegExecutable = null;
            return null;
        }

        public static IEnumerator LoadAudioClipCoroutine(string filePath, Action<AudioClip, string> onComplete)
        {
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
            {
                onComplete?.Invoke(null, "Audio file not found.");
                yield break;
            }

            string ext = Path.GetExtension(filePath);
            AudioType nativeType = GetUnityAudioType(ext);

            if (nativeType != AudioType.UNKNOWN)
            {
                AudioClip nativeClip = null;
                string nativeErr = null;
                yield return LoadViaUnityWebRequest(filePath, nativeType, (c, err) =>
                {
                    nativeClip = c;
                    nativeErr = err;
                });

                if (nativeClip != null)
                {
                    CleanupLastTempWav();
                    onComplete?.Invoke(nativeClip, null);
                    yield break;
                }

                Debug.LogWarning($"[LocalMusicLibrary] Native load failed for '{filePath}' ({nativeErr}); trying ffmpeg fallback...");
            }

            string ffmpeg = ResolveFfmpegPath();
            if (string.IsNullOrEmpty(ffmpeg))
            {
                onComplete?.Invoke(null, $"Cannot decode '{Path.GetFileName(filePath)}': ffmpeg not found.");
                yield break;
            }

            string tempWav = null;
            string ffmpegErr = null;
            bool done = false;

            try { Directory.CreateDirectory(CacheDir); } catch { }
            tempWav = Path.Combine(CacheDir, "track_" + Guid.NewGuid().ToString("N") + ".wav");

            string srcArg = EscapeArg(filePath);
            string dstArg = EscapeArg(tempWav);

            var worker = new Thread(() =>
            {
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = ffmpeg,
                        Arguments = $"-y -v error -i \"{srcArg}\" -vn -acodec pcm_s16le -ar 44100 -ac 2 \"{dstArg}\"",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    using (var proc = Process.Start(psi))
                    {
                        if (proc == null)
                        {
                            ffmpegErr = "Failed to start ffmpeg.";
                        }
                        else
                        {
                            proc.WaitForExit();
                            if (proc.ExitCode != 0 || !File.Exists(tempWav))
                            {
                                ffmpegErr = $"ffmpeg exited with code {proc.ExitCode}";
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    ffmpegErr = ex.Message;
                }
                finally
                {
                    done = true;
                }
            })
            {
                IsBackground = true,
                Name = "MateEngineFfmpegDecode"
            };
            worker.Start();

            while (!done)
                yield return null;

            if (!string.IsNullOrEmpty(ffmpegErr) || !File.Exists(tempWav))
            {
                TryDeleteFile(tempWav);
                onComplete?.Invoke(null, $"ffmpeg decode failed: {ffmpegErr}");
                yield break;
            }

            AudioClip decodedClip = null;
            string wavErr = null;
            yield return LoadViaUnityWebRequest(tempWav, AudioType.WAV, (c, err) =>
            {
                decodedClip = c;
                wavErr = err;
            });

            CleanupLastTempWav();
            if (decodedClip != null)
            {
                decodedClip.name = Path.GetFileNameWithoutExtension(filePath);
                lastTempWavPath = tempWav;
                onComplete?.Invoke(decodedClip, null);
            }
            else
            {
                TryDeleteFile(tempWav);
                onComplete?.Invoke(null, $"Failed to load decoded WAV: {wavErr}");
            }
        }

        private static IEnumerator LoadViaUnityWebRequest(string filePath, AudioType audioType, Action<AudioClip, string> onComplete)
        {
            string uri;
            try
            {
                uri = new Uri(Path.GetFullPath(filePath)).AbsoluteUri;
            }
            catch (Exception ex)
            {
                onComplete?.Invoke(null, ex.Message);
                yield break;
            }

            using (var req = UnityWebRequestMultimedia.GetAudioClip(uri, audioType))
            {
                yield return req.SendWebRequest();

                if (req.result != UnityWebRequest.Result.Success)
                {
                    onComplete?.Invoke(null, req.error);
                    yield break;
                }

                AudioClip clip = null;
                try
                {
                    clip = DownloadHandlerAudioClip.GetContent(req);
                }
                catch (Exception ex)
                {
                    onComplete?.Invoke(null, ex.Message);
                    yield break;
                }

                if (clip == null || clip.length <= 0f)
                {
                    if (clip != null) UnityEngine.Object.Destroy(clip);
                    onComplete?.Invoke(null, "Loaded clip is empty.");
                    yield break;
                }

                clip.name = Path.GetFileNameWithoutExtension(filePath);
                onComplete?.Invoke(clip, null);
            }
        }

        public static void CleanupLastTempWav()
        {
            if (!string.IsNullOrEmpty(lastTempWavPath))
            {
                TryDeleteFile(lastTempWavPath);
                lastTempWavPath = null;
            }
        }

        public static void CleanupAllCache()
        {
            CleanupLastTempWav();
            try
            {
                if (Directory.Exists(CacheDir))
                {
                    var files = Directory.GetFiles(CacheDir, "track_*.wav");
                    for (int i = 0; i < files.Length; i++) TryDeleteFile(files[i]);
                }
            }
            catch { }
        }

        private static void TryDeleteFile(string path)
        {
            try { if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path); } catch { }
        }

        private static string NormalizeFolder(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            try
            {
                string full = Path.GetFullPath(path.Trim());
                return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                return path.Trim();
            }
        }

        private static string EscapeArg(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }
    }
}
