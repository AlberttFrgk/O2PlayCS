using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace O2Play
{
    public enum OjnDifficulty
    {
        EX = 0, // Easy
        NX = 1, // Normal
        HX = 2  // Hard
    }

    public static class OjnParser
    {
        private const long MaxOjnFileBytes = 64L * 1024 * 1024;
        private const int MaxOjnMeasure = 100_000;

        // Registered once for the process instead of on every DecodeString call.
        static OjnParser()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }

        public static BmsChart Parse(string filePath, AudioEngine? audio = null, OjnDifficulty? preferredDifficulty = null)
        {
            if (!File.Exists(filePath))
                throw new FileNotFoundException($"OJN file not found: {filePath}");

            var fi = new FileInfo(filePath);
            if (fi.Length > MaxOjnFileBytes)
                throw new InvalidDataException("OJN file exceeds maximum allowed size.");

            byte[] rawBytes = File.ReadAllBytes(filePath);
            byte[] data = Decrypt(rawBytes);

            if (data.Length < 300)
                throw new InvalidDataException("OJN file is too small to contain a valid header.");

            using var ms = new MemoryStream(data);
            using var reader = new BinaryReader(ms);

            OjnHeaderData header = ReadOjnHeader(reader);
            var (diff, offset, blockCount, level) = ResolveDifficultySelection(header, preferredDifficulty);

            var chart = BuildChartFromHeader(filePath, header, diff, level);
            List<ParsedNoteEvent> parsedEvents = ReadParsedEvents(reader, ms, offset, blockCount, data.Length);
            SimulateChartTimingAndNotes(chart, header.Bpm, parsedEvents);

            LoadOjmAudioForChart(filePath, header.OjmName, audio, chart);
            return chart;
        }

        private static OjnHeaderData ReadOjnHeader(BinaryReader reader)
        {
            // Read 300-byte O2Jam chart header while skipping unused legacy/metadata fields.
            _ = reader.ReadInt32();   // songId
            _ = reader.ReadBytes(4);  // signature
            _ = reader.ReadSingle();  // encodingVersion
            int genreInt = reader.ReadInt32();
            float bpm = reader.ReadSingle();
            short levelEx = reader.ReadInt16();
            short levelNx = reader.ReadInt16();
            short levelHx = reader.ReadInt16();
            _ = reader.ReadInt16();   // unk1
            _ = reader.ReadInt32();   // eventCountEx
            _ = reader.ReadInt32();   // eventCountNx
            _ = reader.ReadInt32();   // eventCountHx
            int noteCountEx = reader.ReadInt32();
            int noteCountNx = reader.ReadInt32();
            int noteCountHx = reader.ReadInt32();
            _ = reader.ReadInt32();   // measureCountEx
            _ = reader.ReadInt32();   // measureCountNx
            _ = reader.ReadInt32();   // measureCountHx
            int blockCountEx = reader.ReadInt32();
            int blockCountNx = reader.ReadInt32();
            int blockCountHx = reader.ReadInt32();
            _ = reader.ReadInt16();   // oldEncodingVersion
            _ = reader.ReadInt16();   // oldSongId
            _ = reader.ReadBytes(20); // oldGenre
            _ = reader.ReadInt32();   // thumbnailSize
            _ = reader.ReadInt32();   // fileVersion
            byte[] titleBytes = reader.ReadBytes(64);
            byte[] artistBytes = reader.ReadBytes(32);
            byte[] noteArrangerBytes = reader.ReadBytes(32);
            byte[] ojmBytes = reader.ReadBytes(32);
            _ = reader.ReadInt32();   // coverSize
            _ = reader.ReadInt32();   // durationEx
            _ = reader.ReadInt32();   // durationNx
            _ = reader.ReadInt32();   // durationHx
            int blockOffsetEx = reader.ReadInt32();
            int blockOffsetNx = reader.ReadInt32();
            int blockOffsetHx = reader.ReadInt32();
            _ = reader.ReadInt32();   // coverOffset

            return new OjnHeaderData
            {
                Genre = DecodeOjnGenre(genreInt),
                Bpm = bpm,
                LevelEx = levelEx,
                LevelNx = levelNx,
                LevelHx = levelHx,
                NoteCountEx = noteCountEx,
                NoteCountNx = noteCountNx,
                NoteCountHx = noteCountHx,
                BlockCountEx = blockCountEx,
                BlockCountNx = blockCountNx,
                BlockCountHx = blockCountHx,
                BlockOffsetEx = blockOffsetEx,
                BlockOffsetNx = blockOffsetNx,
                BlockOffsetHx = blockOffsetHx,
                HasEx = blockCountEx > 0 && blockOffsetEx > 0,
                HasNx = blockCountNx > 0 && blockOffsetNx > 0,
                HasHx = blockCountHx > 0 && blockOffsetHx > 0,
                Title = DecodeString(titleBytes),
                Artist = DecodeString(artistBytes),
                NoteArranger = DecodeString(noteArrangerBytes),
                OjmName = DecodeString(ojmBytes)
            };
        }

        private static string DecodeOjnGenre(int genreInt)
        {
            return genreInt switch
            {
                0 => "Ballad",
                1 => "Rock",
                2 => "Dance",
                3 => "Techno",
                4 => "HipHop",
                5 => "Soul",
                6 => "Jazz",
                7 => "Funk",
                8 => "Classical",
                9 => "Traditional",
                _ => "Etc."
            };
        }

        private static (OjnDifficulty Diff, int Offset, int BlockCount, int Level) ResolveDifficultySelection(
            OjnHeaderData header,
            OjnDifficulty? preferredDifficulty)
        {
            OjnDifficulty diff = ResolveAvailableDifficulty(
                preferredDifficulty ?? OjnDifficulty.HX,
                header.HasEx,
                header.HasNx,
                header.HasHx);

            if (diff == OjnDifficulty.EX && header.HasEx)
                return (diff, header.BlockOffsetEx, header.BlockCountEx, header.LevelEx);
            if (diff == OjnDifficulty.NX && header.HasNx)
                return (diff, header.BlockOffsetNx, header.BlockCountNx, header.LevelNx);
            if (diff == OjnDifficulty.HX && header.HasHx)
                return (diff, header.BlockOffsetHx, header.BlockCountHx, header.LevelHx);

            return (diff, 0, 0, 0);
        }

        private static OjnDifficulty ResolveAvailableDifficulty(OjnDifficulty preferred, bool hasEx, bool hasNx, bool hasHx)
        {
            if (preferred == OjnDifficulty.HX && !hasHx)
            {
                if (hasNx) return OjnDifficulty.NX;
                return hasEx ? OjnDifficulty.EX : OjnDifficulty.HX;
            }
            if (preferred == OjnDifficulty.NX && !hasNx)
            {
                if (hasHx) return OjnDifficulty.HX;
                return hasEx ? OjnDifficulty.EX : OjnDifficulty.NX;
            }
            if (preferred == OjnDifficulty.EX && !hasEx)
            {
                if (hasNx) return OjnDifficulty.NX;
                return hasHx ? OjnDifficulty.HX : OjnDifficulty.EX;
            }
            return preferred;
        }

        private static BmsChart BuildChartFromHeader(string filePath, OjnHeaderData header, OjnDifficulty diff, int level)
        {
            var chart = new BmsChart
            {
                FilePath = filePath,
                CurrentDifficulty = diff,
                Header = new BmsHeader
                {
                    Title = !string.IsNullOrEmpty(header.Title) ? header.Title : Path.GetFileNameWithoutExtension(filePath),
                    Artist = header.Artist,
                    Noter = header.NoteArranger,
                    Genre = header.Genre,
                    InitialBpm = BmsChart.SanitizeBpm(header.Bpm),
                    PlayLevel = level
                }
            };

            chart.AvailableDifficulties[(int)OjnDifficulty.EX] = header.HasEx;
            chart.AvailableDifficulties[(int)OjnDifficulty.NX] = header.HasNx;
            chart.AvailableDifficulties[(int)OjnDifficulty.HX] = header.HasHx;

            chart.DifficultyLevels[(int)OjnDifficulty.EX] = header.LevelEx;
            chart.DifficultyLevels[(int)OjnDifficulty.NX] = header.LevelNx;
            chart.DifficultyLevels[(int)OjnDifficulty.HX] = header.LevelHx;

            chart.DifficultyNoteCounts[(int)OjnDifficulty.EX] = header.NoteCountEx;
            chart.DifficultyNoteCounts[(int)OjnDifficulty.NX] = header.NoteCountNx;
            chart.DifficultyNoteCounts[(int)OjnDifficulty.HX] = header.NoteCountHx;

            return chart;
        }

        private static List<ParsedNoteEvent> ReadParsedEvents(BinaryReader reader, MemoryStream ms, int offset, int blockCount, long dataLength)
        {
            var parsedEvents = new List<ParsedNoteEvent>();
            if (offset <= 0 || blockCount <= 0 || offset >= dataLength) return parsedEvents;

            ms.Position = offset;
            for (int b = 0; b < blockCount; b++)
            {
                if (ms.Position + 8 > ms.Length) break;
                int measure = reader.ReadInt32();
                short channel = reader.ReadInt16();
                short eventCount = reader.ReadInt16();

                if (eventCount < 0) break;
                if (eventCount == 0 || eventCount > 192) continue;

                int dataLen = eventCount * 4;
                if (ms.Position + dataLen > ms.Length) break;
                byte[] blockData = reader.ReadBytes(dataLen);

                if (measure >= 0 && measure <= MaxOjnMeasure)
                {
                    ReadBlockEvents(blockData, measure, channel, eventCount, parsedEvents);
                }
            }

            // Measure length and BPM changes must precede note events at the same position.
            parsedEvents.Sort((a, b) =>
            {
                double posA = a.Measure + a.Position;
                double posB = b.Measure + b.Position;
                int cmp = posA.CompareTo(posB);
                return cmp != 0 ? cmp : a.Channel.CompareTo(b.Channel);
            });
            return parsedEvents;
        }

        private static void ReadBlockEvents(byte[] blockData, int measure, short channel, short eventCount, List<ParsedNoteEvent> parsedEvents)
        {
            for (int f = 0; f < eventCount; f++)
            {
                double position = (double)f / eventCount;
                if (channel == 0 || channel == 1)
                {
                    float val = BitConverter.ToSingle(blockData, f * 4);
                    if (val == 0) continue;

                    parsedEvents.Add(new ParsedNoteEvent
                    {
                        Measure = measure,
                        Channel = channel,
                        Position = position,
                        Value = val,
                        CellSize = eventCount
                    });
                    continue;
                }

                short noteVal = BitConverter.ToInt16(blockData, f * 4);
                if (noteVal == 0) continue;

                parsedEvents.Add(DecodeNoteBlockEvent(blockData, f, measure, channel, eventCount, position, noteVal));
            }
        }

        private static ParsedNoteEvent DecodeNoteBlockEvent(byte[] blockData, int index, int measure, short channel, short eventCount, double position, short val)
        {
            byte volPan = blockData[index * 4 + 2];
            byte type = blockData[index * 4 + 3];

            float sampleVal = (float)val - 1.0f;
            if (type % 8 > 3 || type == 4)
            {
                sampleVal += 1000.0f;
            }

            float volume = ((volPan >> 4) & 0x0F) / 16.0f;
            if (volume == 0.0f) volume = 1.0f;

            float pan = (float)(volPan & 0x0F);
            if (pan == 0.0f) pan = 8.0f;
            pan = (pan - 8.0f) / 8.0f;

            return new ParsedNoteEvent
            {
                Measure = measure,
                Channel = channel,
                Position = position,
                Value = sampleVal,
                CellSize = eventCount,
                Volume = volume,
                Pan = pan,
                EventType = type % 4 // 2 = HoldStart, 3 = HoldEnd, default = Tap
            };
        }

        private static void SimulateChartTimingAndNotes(BmsChart chart, float headerBpm, List<ParsedNoteEvent> parsedEvents)
        {
            // Linear timing simulation matching O2Game OJN.cpp
            const double BeatsPerMsec = 4.0 * 60.0 * 1000.0;
            const double StartTime = 1500.0;

            double currentBPM = headerBpm;

            chart.BpmChanges.Add(new BmsBpmChange
            {
                Tick = 0,
                TimeSeconds = StartTime / 1000.0,
                Bpm = BmsChart.SanitizeBpm(currentBPM)
            });

            var sim = new TimingSimulationState(currentBPM, StartTime);

            foreach (var ev in parsedEvents)
            {
                while (ev.Measure > sim.CurrentMeasure)
                {
                    FinalizeCurrentMeasure(chart, sim, BeatsPerMsec);
                }

                double position = ev.Position * sim.MeasureFraction;
                sim.Timer += (BeatsPerMsec * (position - sim.MeasurePosition)) / sim.CurrentBpm;
                sim.CurrentTick += (position - sim.MeasurePosition) * 192.0;
                sim.MeasurePosition = position;

                ApplySimulatedEvent(chart, sim, ev);
            }

            FinalizeCurrentMeasure(chart, sim, BeatsPerMsec);
            AppendTrailingMeasures(chart, sim, BeatsPerMsec);

            chart.Notes.Sort((a, b) =>
            {
                int cmp = a.TimeSeconds.CompareTo(b.TimeSeconds);
                return cmp != 0 ? cmp : a.Lane.CompareTo(b.Lane);
            });
        }

        private static void FinalizeCurrentMeasure(BmsChart chart, TimingSimulationState sim, double beatsPerMsec)
        {
            sim.Timer += (beatsPerMsec * (sim.MeasureFraction - sim.MeasurePosition)) / sim.CurrentBpm;
            sim.CurrentTick += (sim.MeasureFraction - sim.MeasurePosition) * 192.0;

            chart.Measures.Add(new BmsMeasure
            {
                Index = sim.CurrentMeasure,
                LengthFactor = sim.MeasureFraction,
                StartTick = sim.MeasureStartTick,
                EndTick = sim.CurrentTick,
                StartTimeSeconds = sim.MeasureStartTimer / 1000.0,
                DurationSeconds = (sim.Timer - sim.MeasureStartTimer) / 1000.0
            });
            chart.MeasureFactors[sim.CurrentMeasure] = sim.MeasureFraction;

            sim.CurrentMeasure++;
            sim.MeasurePosition = 0.0;
            sim.MeasureFraction = 1.0;
            sim.MeasureStartTimer = sim.Timer;
            sim.MeasureStartTick = sim.CurrentTick;
        }

        private static void AppendTrailingMeasures(BmsChart chart, TimingSimulationState sim, double beatsPerMsec)
        {
            for (int p = 1; p <= 2; p++)
            {
                sim.MeasureStartTick = sim.CurrentTick;
                sim.MeasureStartTimer = sim.Timer;
                sim.Timer += beatsPerMsec / sim.CurrentBpm;
                sim.CurrentTick += 192.0;

                chart.Measures.Add(new BmsMeasure
                {
                    Index = sim.CurrentMeasure,
                    LengthFactor = 1.0,
                    StartTick = sim.MeasureStartTick,
                    EndTick = sim.CurrentTick,
                    StartTimeSeconds = sim.MeasureStartTimer / 1000.0,
                    DurationSeconds = (sim.Timer - sim.MeasureStartTimer) / 1000.0
                });
                chart.MeasureFactors[sim.CurrentMeasure] = 1.0;
                sim.CurrentMeasure++;
            }
        }

        private static void ApplySimulatedEvent(BmsChart chart, TimingSimulationState sim, ParsedNoteEvent ev)
        {
            if (ev.Channel == 0)
            {
                sim.MeasureFraction = ev.Value;
                return;
            }

            if (ev.Channel == 1)
            {
                sim.CurrentBpm = ev.Value;
                chart.BpmChanges.Add(new BmsBpmChange
                {
                    Tick = sim.CurrentTick,
                    TimeSeconds = sim.Timer / 1000.0,
                    Bpm = BmsChart.SanitizeBpm(sim.CurrentBpm)
                });
                return;
            }

            if (ev.Channel < 9)
            {
                ApplyPlayableLaneEvent(chart, sim, ev);
                return;
            }

            chart.Notes.Add(new BmsNote
            {
                Lane = 0,
                Value = (int)ev.Value,
                Tick = sim.CurrentTick,
                DurationTicks = 0,
                TimeSeconds = sim.Timer / 1000.0,
                DurationSeconds = 0,
                Volume = ev.Volume,
                Pan = ev.Pan,
                Measure = ev.Measure,
                Position = (float)(ev.Measure + ev.Position)
            });
        }

        private static void ApplyPlayableLaneEvent(BmsChart chart, TimingSimulationState sim, ParsedNoteEvent ev)
        {
            int laneIndex = ev.Channel - 2;
            if (laneIndex < 0 || laneIndex >= 7) return;

            switch (ev.EventType)
            {
                case 2: // HoldStart
                    sim.HoldNotesTimer[laneIndex] = sim.Timer;
                    sim.HoldNotesTick[laneIndex] = sim.CurrentTick;
                    sim.HoldNotesPos[laneIndex] = (float)(ev.Measure + ev.Position);
                    sim.HoldActive[laneIndex] = true;
                    sim.HoldSampleId[laneIndex] = (int)ev.Value;
                    break;

                case 3: // HoldEnd
                    if (!sim.HoldActive[laneIndex]) break;
                    int sampleRef = (int)ev.Value;
                    if (sampleRef == 0 && sim.HoldSampleId[laneIndex] > 0)
                        sampleRef = sim.HoldSampleId[laneIndex];

                    chart.Notes.Add(new BmsNote
                    {
                        Lane = laneIndex + 1,
                        Value = sampleRef,
                        Tick = sim.HoldNotesTick[laneIndex],
                        DurationTicks = Math.Max(0, sim.CurrentTick - sim.HoldNotesTick[laneIndex]),
                        TimeSeconds = sim.HoldNotesTimer[laneIndex] / 1000.0,
                        DurationSeconds = Math.Max(0, (sim.Timer - sim.HoldNotesTimer[laneIndex]) / 1000.0),
                        Volume = ev.Volume,
                        Pan = ev.Pan,
                        Measure = ev.Measure,
                        Position = sim.HoldNotesPos[laneIndex]
                    });
                    sim.HoldActive[laneIndex] = false;
                    break;

                default:
                    chart.Notes.Add(new BmsNote
                    {
                        Lane = laneIndex + 1,
                        Value = (int)ev.Value,
                        Tick = sim.CurrentTick,
                        DurationTicks = 0,
                        TimeSeconds = sim.Timer / 1000.0,
                        DurationSeconds = 0,
                        Volume = ev.Volume,
                        Pan = ev.Pan,
                        Measure = ev.Measure,
                        Position = (float)(ev.Measure + ev.Position)
                    });
                    break;
            }
        }

        private static void LoadOjmAudioForChart(string filePath, string ojmName, AudioEngine? audio, BmsChart chart)
        {
            if (audio == null) return;

            string ojmPath = FindOjmPath(filePath, ojmName);
            if (!File.Exists(ojmPath))
            {
                Logger.Warn($"[OJN] OJM file not found for {filePath} (expected: '{ojmName}')");
                return;
            }

            var decodedSamples = OjmDecoder.LoadArchive(ojmPath);
            audio.LoadArchiveSamples(ojmPath, decodedSamples);

            foreach (int sampleId in decodedSamples.Keys)
            {
                chart.Header.Wavs[sampleId] = $"ojm_{sampleId}.wav";
            }
        }

        public static string FindOjmPath(string ojnFilePath, string? ojmNameInHeader = null)
        {
            string dir = Path.GetDirectoryName(ojnFilePath) ?? "";

            string? headerMatch = TryResolveOjmFromHeader(dir, ojmNameInHeader);
            if (headerMatch != null) return headerMatch;

            string sameName = Path.ChangeExtension(ojnFilePath, ".ojm");
            if (File.Exists(sameName)) return sameName;

            if (Directory.Exists(dir))
            {
                string? caseInsensitiveMatch = FindFileInDirectoryIgnoreCase(dir, Path.GetFileName(sameName));
                if (caseInsensitiveMatch != null) return caseInsensitiveMatch;

                // Fallback: look for any .ojm file in the song folder.
                string? anyOjm = Directory.GetFiles(dir, "*.*")
                    .FirstOrDefault(f => f.EndsWith(".ojm", StringComparison.OrdinalIgnoreCase));
                if (anyOjm != null) return anyOjm;
            }

            return sameName;
        }

        private static string? TryResolveOjmFromHeader(string dir, string? ojmNameInHeader)
        {
            if (string.IsNullOrEmpty(ojmNameInHeader)) return null;

            string cleanName = Path.GetFileName(ojmNameInHeader.Trim());
            if (string.IsNullOrEmpty(cleanName)) return null;

            string headerOjm = Path.Combine(dir, cleanName);
            if (File.Exists(headerOjm)) return headerOjm;

            if (!headerOjm.EndsWith(".ojm", StringComparison.OrdinalIgnoreCase))
            {
                string headerWithExt = headerOjm + ".ojm";
                if (File.Exists(headerWithExt)) return headerWithExt;
            }

            string searchName = cleanName.EndsWith(".ojm", StringComparison.OrdinalIgnoreCase)
                ? cleanName
                : cleanName + ".ojm";
            return Directory.Exists(dir) ? FindFileInDirectoryIgnoreCase(dir, searchName) : null;
        }

        private static string? FindFileInDirectoryIgnoreCase(string dir, string targetFileName)
        {
            return Directory.GetFiles(dir, "*.*")
                .FirstOrDefault(f => string.Equals(Path.GetFileName(f), targetFileName, StringComparison.OrdinalIgnoreCase));
        }

        public static byte[] Decrypt(byte[] fileBytes)
        {
            if (fileBytes.Length < 7) return fileBytes;

            // Encrypted OJN charts start with the "new" magic signature.
            if (fileBytes[0] != (byte)'n' || fileBytes[1] != (byte)'e' || fileBytes[2] != (byte)'w')
            {
                return fileBytes;
            }

            byte blockSize = fileBytes[3];
            byte mainKey = fileBytes[4];
            byte midKey = fileBytes[5];
            byte initialKey = fileBytes[6];

            if (blockSize == 0) return fileBytes;

            byte[] key = new byte[blockSize];
            Array.Fill(key, mainKey);
            key[0] = initialKey;
            key[blockSize / 2] = midKey;

            int totalSize = fileBytes.Length;
            int outputLen = totalSize - 7;
            byte[] output = new byte[outputLen];

            for (int i = 0; i < outputLen; i += blockSize)
            {
                for (int j = 0; j < blockSize; j++)
                {
                    int offset = i + j;
                    if (offset >= outputLen) break;

                    output[offset] = (byte)(fileBytes[totalSize - (offset + 1)] ^ key[j]);
                }
            }

            return output;
        }

        private static string DecodeString(byte[] bytes)
        {
            int len = 0;
            while (len < bytes.Length && bytes[len] != 0) len++;
            if (len == 0) return string.Empty;

            try
            {
                var enc = Encoding.GetEncoding(949); // CP949 / EUC-KR for Korean chart metadata
                return enc.GetString(bytes, 0, len).Trim();
            }
            catch
            {
                return Encoding.Default.GetString(bytes, 0, len).Trim();
            }
        }

        private sealed class OjnHeaderData
        {
            public string Genre = string.Empty;
            public float Bpm;
            public short LevelEx;
            public short LevelNx;
            public short LevelHx;
            public int NoteCountEx;
            public int NoteCountNx;
            public int NoteCountHx;
            public int BlockCountEx;
            public int BlockCountNx;
            public int BlockCountHx;
            public int BlockOffsetEx;
            public int BlockOffsetNx;
            public int BlockOffsetHx;
            public bool HasEx;
            public bool HasNx;
            public bool HasHx;
            public string Title = string.Empty;
            public string Artist = string.Empty;
            public string NoteArranger = string.Empty;
            public string OjmName = string.Empty;
        }

        private sealed class TimingSimulationState
        {
            public double CurrentBpm;
            public double MeasureFraction = 1.0;
            public double MeasurePosition;
            public double Timer;
            public double CurrentTick;
            public double MeasureStartTick;
            public double MeasureStartTimer;
            public int CurrentMeasure;
            public readonly double[] HoldNotesTimer = new double[7];
            public readonly double[] HoldNotesTick = new double[7];
            public readonly float[] HoldNotesPos = new float[7];
            public readonly bool[] HoldActive = new bool[7];
            public readonly int[] HoldSampleId = new int[7];

            public TimingSimulationState(double initialBpm, double startTime)
            {
                CurrentBpm = initialBpm;
                Timer = startTime;
                MeasureStartTimer = startTime;
            }
        }

        private sealed class ParsedNoteEvent
        {
            public int Measure;
            public int Channel;
            public double Position;
            public float Value;
            public int CellSize;
            public float Volume = 1.0f;
            public float Pan = 0.0f;
            public int EventType = 0;
        }
    }
}
