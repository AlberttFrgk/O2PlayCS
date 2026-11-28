using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace O2Play
{
    public static class SongLoader
    {
        private static bool _isDialogOpen = false;

        public static void OpenSongDialog(IntPtr hwnd, Action<string> onFileSelected)
        {
            if (_isDialogOpen) return;
            _isDialogOpen = true;

            var dialogThread = new Thread(() =>
            {
                try
                {
                    using var ofd = new OpenFileDialog
                    {
                        Title = "Open File",
                        Filter = "Chart Files (*.bms;*.bme;*.bml;*.ojn)|*.bms;*.bme;*.bml;*.ojn|All Files (*.*)|*.*",
                        RestoreDirectory = true
                    };

                    if (ofd.ShowDialog(new Win32WindowWrapper(hwnd)) == DialogResult.OK)
                    {
                        onFileSelected(ofd.FileName);
                    }
                }
                catch (Exception ex)
                {
                    MessageBox.Show("Failed to open file: " + ex.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                finally
                {
                    _isDialogOpen = false;
                }
            });
            dialogThread.SetApartmentState(ApartmentState.STA);
            dialogThread.Start();
        }

        public static BmsChart? LoadSong(string filePath, AudioEngine audio, OjnDifficulty? preferredDifficulty, IntPtr hwnd)
        {
            if (filePath.EndsWith(".ojn", StringComparison.OrdinalIgnoreCase))
            {
                return LoadOjnSong(filePath, audio, preferredDifficulty, hwnd);
            }
            else
            {
                return LoadBmsSong(filePath, audio, hwnd);
            }
        }

        private static BmsChart? LoadOjnSong(string filePath, AudioEngine audio, OjnDifficulty? preferredDifficulty, IntPtr hwnd)
        {
            string ojmPath = OjnParser.FindOjmPath(filePath);

            bool isOjnWithCachedAudio = !string.IsNullOrEmpty(ojmPath)
                && File.Exists(ojmPath)
                && audio.HasArchiveLoaded(ojmPath);

            if (!isOjnWithCachedAudio)
            {
                audio.Clear();
            }

            var chart = OjnParser.Parse(filePath, audio, preferredDifficulty);

            if (!File.Exists(ojmPath) && chart.Header.Wavs.Count == 0 &&
                !TryLocateMissingOjmArchive(filePath, ojmPath, audio, chart, hwnd))
            {
                return null;
            }

            return chart;
        }

        private static bool TryLocateMissingOjmArchive(string filePath, string ojmPath, AudioEngine audio, BmsChart chart, IntPtr hwnd)
        {
            string ojmFileName = Path.GetFileName(ojmPath);
            using var ofd = new OpenFileDialog
            {
                Title = $"Locate Missing File: {ojmFileName}",
                Filter = "O2Jam Audio Archive (*.ojm)|*.ojm|All Files (*.*)|*.*",
                InitialDirectory = Path.GetDirectoryName(filePath) ?? "",
                RestoreDirectory = true
            };

            try
            {
                ofd.FileName = ojmFileName;
            }
            catch (Exception)
            {
                // Ignore invalid default FileName rejected by the common file dialog.
            }

            if (ofd.ShowDialog(new Win32WindowWrapper(hwnd)) == DialogResult.OK && File.Exists(ofd.FileName))
            {
                var samples = OjmDecoder.LoadArchive(ofd.FileName);
                audio.LoadArchiveSamples(ofd.FileName, samples);
                foreach (int sampleId in samples.Keys)
                {
                    chart.Header.Wavs[sampleId] = $"ojm_{sampleId}.wav";
                }
                return true;
            }

            var result = MessageBox.Show(
                new Win32WindowWrapper(hwnd),
                $"Matching .ojm audio archive was not located for this chart:\n\n{Path.GetFileName(filePath)}\n\nContinue loading chart without sound?",
                "Missing OJM Audio Archive",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);

            return result == DialogResult.Yes;
        }

        private static BmsChart? LoadBmsSong(string filePath, AudioEngine audio, IntPtr hwnd)
        {
            audio.Clear();

            var chart = BmsParser.Parse(filePath);
            string fullChartPath = Path.GetFullPath(filePath);
            string songDirectory = Path.GetDirectoryName(fullChartPath) ?? AppContext.BaseDirectory;
            var resolvedSounds = new Dictionary<int, string>();
            var missingSounds = new List<KeyValuePair<int, string>>();

            CollectSongSounds(songDirectory, chart.Header.Wavs, resolvedSounds, missingSounds);

            if (missingSounds.Count > 0 &&
                !ResolveMissingBmsSounds(songDirectory, hwnd, resolvedSounds, missingSounds))
            {
                return null;
            }

            foreach (var kvp in resolvedSounds)
            {
                audio.LoadSound(kvp.Key, kvp.Value);
            }

            if (missingSounds.Count > 0)
            {
                Logger.Warn($"[BMS] {missingSounds.Count} audio file(s) not found");
            }

            return chart;
        }

        private static void CollectSongSounds(
            string songDirectory,
            Dictionary<int, string> wavs,
            Dictionary<int, string> resolvedSounds,
            List<KeyValuePair<int, string>> missingSounds)
        {
            string canonicalDir = Path.GetFullPath(songDirectory);
            string canonicalDirWithSep = Path.EndsInDirectorySeparator(canonicalDir)
                ? canonicalDir
                : canonicalDir + Path.DirectorySeparatorChar;

            foreach (var kvp in wavs)
            {
                if (!TryResolveSongWavPath(canonicalDir, canonicalDirWithSep, kvp.Value, out string full, out string rel))
                    continue;

                bool found = File.Exists(full);
                if (!found && TryFindFallbackAudioFile(canonicalDir, canonicalDirWithSep, rel, out string fallbackPath))
                {
                    full = fallbackPath;
                    found = true;
                }

                if (found)
                {
                    resolvedSounds[kvp.Key] = full;
                }
                else
                {
                    missingSounds.Add(kvp);
                }
            }
        }

        private static bool ResolveMissingBmsSounds(
            string songDirectory,
            IntPtr hwnd,
            Dictionary<int, string> resolvedSounds,
            List<KeyValuePair<int, string>> missingSounds)
        {
            string lastLocatedDir = songDirectory;
            bool skipRemaining = false;

            for (int i = 0; i < missingSounds.Count && !skipRemaining; i++)
            {
                var kvp = missingSounds[i];
                string cleanFileName = Path.GetFileName(kvp.Value);

                if (TryAutoLocateInLastDir(lastLocatedDir, cleanFileName, out string autoPath))
                {
                    resolvedSounds[kvp.Key] = autoPath;
                    continue;
                }

                string initialDir = Directory.Exists(lastLocatedDir) ? lastLocatedDir : songDirectory;
                if (PromptForMissingAudioFile(hwnd, initialDir, cleanFileName, i, missingSounds.Count, out string selectedPath))
                {
                    resolvedSounds[kvp.Key] = selectedPath;
                    lastLocatedDir = Path.GetDirectoryName(selectedPath) ?? lastLocatedDir;
                }
                else if (!ConfirmSkipMissingSound(hwnd, cleanFileName, i, missingSounds.Count, ref skipRemaining))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool TryAutoLocateInLastDir(string lastLocatedDir, string cleanFileName, out string foundPath)
        {
            foundPath = string.Empty;
            if (string.IsNullOrEmpty(lastLocatedDir) || !Directory.Exists(lastLocatedDir))
            {
                return false;
            }

            string candidate = Path.Combine(lastLocatedDir, cleanFileName);
            if (File.Exists(candidate))
            {
                foundPath = candidate;
                return true;
            }

            string noExt = Path.GetFileNameWithoutExtension(cleanFileName);
            string[] exts = { ".mp3", ".wav", ".ogg" };
            string? match = exts.Select(ext => Path.Combine(lastLocatedDir, noExt + ext)).FirstOrDefault(File.Exists);
            if (match != null)
            {
                foundPath = match;
                return true;
            }

            return false;
        }

        private static bool PromptForMissingAudioFile(IntPtr hwnd, string initialDir, string cleanFileName, int index, int totalCount, out string selectedPath)
        {
            selectedPath = string.Empty;
            using var ofd = new OpenFileDialog
            {
                Title = totalCount > 1
                    ? $"Locate Missing File ({index + 1} of {totalCount}): {cleanFileName}"
                    : $"Locate Missing File: {cleanFileName}",
                Filter = GetAudioFileDialogFilter(Path.GetExtension(cleanFileName).ToLowerInvariant()),
                InitialDirectory = initialDir,
                RestoreDirectory = true
            };

            try
            {
                ofd.FileName = SanitizeDialogFileName(cleanFileName);
            }
            catch (Exception)
            {
                // Ignore invalid default FileName rejected by the common file dialog.
            }

            if (ofd.ShowDialog(new Win32WindowWrapper(hwnd)) == DialogResult.OK && File.Exists(ofd.FileName))
            {
                selectedPath = ofd.FileName;
                return true;
            }

            return false;
        }

        private static string GetAudioFileDialogFilter(string extLower)
        {
            return extLower switch
            {
                ".mp3" => "MP3 Audio (*.mp3)|*.mp3|All Audio Files (*.mp3;*.wav;*.ogg)|*.mp3;*.wav;*.ogg|All Files (*.*)|*.*",
                ".ogg" => "Ogg Vorbis (*.ogg)|*.ogg|All Audio Files (*.mp3;*.wav;*.ogg)|*.mp3;*.wav;*.ogg|All Files (*.*)|*.*",
                _ => "Audio Files (*.wav;*.mp3;*.ogg)|*.wav;*.mp3;*.ogg|Waveform Audio (*.wav)|*.wav|MP3 Audio (*.mp3)|*.mp3|All Files (*.*)|*.*"
            };
        }

        private static string SanitizeDialogFileName(string fileName)
        {
            string safeName = fileName;
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                safeName = safeName.Replace(c, '_');
            }
            return safeName;
        }

        private static bool ConfirmSkipMissingSound(IntPtr hwnd, string cleanFileName, int index, int totalCount, ref bool skipRemaining)
        {
            string promptMsg = totalCount > (index + 1)
                ? $"Could not locate '{cleanFileName}'.\n\nDo you want to continue loading the chart without this file, or cancel?"
                : $"Could not locate '{cleanFileName}'.\n\nContinue loading chart without this audio file?";

            var confirmResult = MessageBox.Show(
                new Win32WindowWrapper(hwnd),
                promptMsg,
                "Missing Audio File",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);

            if (confirmResult != DialogResult.Yes)
            {
                return false;
            }

            if (totalCount > (index + 1))
            {
                var skipAllResult = MessageBox.Show(
                    new Win32WindowWrapper(hwnd),
                    $"There are {totalCount - (index + 1)} more missing audio files.\n\nSkip remaining missing files and load the chart now?",
                    "Skip Remaining Missing Files?",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);

                if (skipAllResult == DialogResult.Yes)
                {
                    skipRemaining = true;
                }
            }

            return true;
        }

        private static bool TryResolveSongWavPath(string canonicalDir, string canonicalDirWithSep, string rawWav, out string fullPath, out string relPath)
        {
            fullPath = string.Empty;
            relPath = string.Empty;

            if (string.IsNullOrWhiteSpace(rawWav) || rawWav.IndexOf('\0') >= 0 || rawWav.IndexOf(':') >= 0)
                return false;

            string rel = rawWav.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
            if (string.IsNullOrWhiteSpace(rel) || Path.IsPathRooted(rel))
                return false;

            try
            {
                string full = Path.GetFullPath(Path.Combine(canonicalDir, rel));
                if (!full.StartsWith(canonicalDirWithSep, StringComparison.OrdinalIgnoreCase))
                    return false;

                fullPath = full;
                relPath = rel;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryFindFallbackAudioFile(string canonicalDir, string canonicalDirWithSep, string rel, out string resolvedPath)
        {
            resolvedPath = string.Empty;
            string fileName = Path.GetFileNameWithoutExtension(rel);
            string? subDir = Path.GetDirectoryName(rel);
            string searchDir = string.IsNullOrEmpty(subDir) ? canonicalDir : Path.Combine(canonicalDir, subDir);

            string canonicalSearchDir;
            try
            {
                canonicalSearchDir = Path.GetFullPath(searchDir);
            }
            catch
            {
                return false;
            }

            bool isInsideSongDir = canonicalSearchDir.Equals(canonicalDir, StringComparison.OrdinalIgnoreCase)
                || canonicalSearchDir.StartsWith(canonicalDirWithSep, StringComparison.OrdinalIgnoreCase);
            if (!isInsideSongDir || !Directory.Exists(canonicalSearchDir))
                return false;

            string[] candidates = { fileName + ".mp3", fileName + ".wav", fileName + ".ogg" };
            string? existingCandidate = candidates
                .Select(c => Path.Combine(canonicalSearchDir, c))
                .FirstOrDefault(File.Exists);
            if (existingCandidate != null)
            {
                resolvedPath = existingCandidate;
                return true;
            }

            try
            {
                string relFileName = Path.GetFileName(rel);
                string? matchingFile = Directory.GetFiles(canonicalSearchDir)
                    .FirstOrDefault(file =>
                        Path.GetFileName(file).Equals(relFileName, StringComparison.OrdinalIgnoreCase) ||
                        Path.GetFileNameWithoutExtension(file).Equals(fileName, StringComparison.OrdinalIgnoreCase));
                if (matchingFile != null)
                {
                    resolvedPath = matchingFile;
                    return true;
                }
            }
            catch (Exception)
            {
                // Ignore inaccessible subdirectories when scanning for fallback audio extensions.
            }

            return false;
        }
    }
}

