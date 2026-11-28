using System;
using System.Collections.Generic;

namespace O2Play
{
    public class JudgeManager
    {
        public const double HitWindowSeconds = 0.180;
        public const double EarlyReleaseToleranceSeconds = 0.080;

        public static void ProcessBackgroundNotes(BmsChart chart, double currentTime, AudioManager audioMgr, bool isPlaying)
        {
            if (chart == null) return;

            foreach (var note in chart.Notes)
            {
                int laneIdx = note.Lane - 1;
                if ((note.IsKeysound || laneIdx < 0 || laneIdx > 6) && !note.IsHit && currentTime >= note.TimeSeconds)
                {
                    TriggerBackgroundNote(note, currentTime, audioMgr, isPlaying);
                }
            }
        }

        private static void TriggerBackgroundNote(BmsNote note, double currentTime, AudioManager audioMgr, bool isPlaying)
        {
            note.IsHit = true;
            if (!audioMgr.Audio.IsBgmTrack(note.SoundIndex))
            {
                audioMgr.PlayBackgroundKeysound(note.SoundIndex, note.Volume, note.Pan);
                return;
            }

            double dur = audioMgr.Audio.GetBgmDuration(note.SoundIndex);
            double offset = Math.Max(0, currentTime - note.TimeSeconds);
            bool withinDuration = dur <= 0.0 || offset < dur;
            if (withinDuration && (audioMgr.Audio.CurrentBgmIndex != note.SoundIndex || !audioMgr.Audio.IsBgmPlaying))
            {
                audioMgr.ActiveBgmStartSongTime = note.TimeSeconds;
                audioMgr.PlayBgm(note.SoundIndex, offset, isPlaying);
            }
        }

        public static void ProcessAutoplay(BmsChart chart, double currentTime, ScoreManager scoreMgr, AnimationManager animation, AudioManager audioMgr)
        {
            if (chart == null) return;

            for (int i = 0; i < chart.Notes.Count; i++)
            {
                var note = chart.Notes[i];
                int laneIdx = note.Lane - 1;
                if (note.IsKeysound || laneIdx < 0 || laneIdx > 6) continue;

                if (note.IsLongNote)
                {
                    ProcessAutoplayLongNote(note, laneIdx, currentTime, scoreMgr, animation, audioMgr);
                }
                else
                {
                    ProcessAutoplayTapNote(chart, i, note, laneIdx, currentTime, scoreMgr, animation, audioMgr);
                }
            }
        }

        private static void ProcessAutoplayLongNote(BmsNote note, int laneIdx, double currentTime, ScoreManager scoreMgr, AnimationManager animation, AudioManager audioMgr)
        {
            double endTime = note.TimeSeconds + note.DurationSeconds;
            if (!note.IsHolding && !note.IsHit && currentTime >= note.TimeSeconds && currentTime < endTime)
            {
                note.IsHolding = true;
                animation.KeyHitTimers[laneIdx] = 0.12f;
                animation.LaneHolding[laneIdx] = true;
                RecordNoteHit(note, scoreMgr, animation, audioMgr);
            }
            else if (note.IsHolding && currentTime < endTime)
            {
                animation.KeyHitTimers[laneIdx] = 0.1f;
            }
            else if (note.IsHolding && currentTime >= endTime)
            {
                note.IsHolding = false;
                note.IsHit = true;
                scoreMgr.AddHit();
                animation.TriggerJudge();
                animation.TriggerCombo();
                animation.LaneHolding[laneIdx] = false;
                animation.LightTimers[laneIdx] = 0;
                animation.HitEffectTimers[laneIdx] = 0.15f;
            }
            else if (!note.IsHit && currentTime >= endTime)
            {
                scoreMgr.AddHit();
                scoreMgr.AddHit();
                note.IsHit = true;
                animation.TriggerJudge();
                animation.TriggerCombo();
                animation.LaneHolding[laneIdx] = false;
            }
        }

        private static void ProcessAutoplayTapNote(BmsChart chart, int noteIndex, BmsNote note, int laneIdx, double currentTime, ScoreManager scoreMgr, AnimationManager animation, AudioManager audioMgr)
        {
            if (note.IsHit || currentTime < note.TimeSeconds) return;

            note.IsHit = true;
            float holdTime = ComputeAutoplayTapHoldTime(chart, noteIndex, note, audioMgr);
            animation.KeyHitTimers[laneIdx] = holdTime;
            animation.LightTimers[laneIdx] = holdTime;
            animation.KeyHitFrames[laneIdx] = 0;
            animation.LightFrames[laneIdx] = 0;
            animation.HitEffectTimers[laneIdx] = 0.15f;
            RecordNoteHit(note, scoreMgr, animation, audioMgr);
        }

        private static float ComputeAutoplayTapHoldTime(BmsChart chart, int noteIndex, BmsNote note, AudioManager audioMgr)
        {
            // Normal note: human-like key tap hold duration (~80ms),
            // releasing early if the next note in the same lane arrives sooner
            float speed = Math.Max(0.1f, audioMgr.MusicSpeed);
            for (int nextIdx = noteIndex + 1; nextIdx < chart.Notes.Count; nextIdx++)
            {
                var next = chart.Notes[nextIdx];
                if (next.Lane != note.Lane || next.IsKeysound) continue;

                double realGap = (next.TimeSeconds - note.TimeSeconds) / speed;
                return realGap > 0.001 ? Math.Clamp((float)(realGap * 0.75), 0.030f, 0.060f) : 0.060f;
            }
            return 0.060f;
        }

        public static void ProcessManualMisses(BmsChart chart, double currentTime, ScoreManager scoreMgr, AnimationManager animation)
        {
            if (chart == null) return;

            foreach (var note in chart.Notes)
            {
                int laneIdx = note.Lane - 1;
                if (note.IsKeysound || laneIdx < 0 || laneIdx > 6 || note.IsHit || note.IsHolding) continue;

                double missTime = note.IsLongNote
                    ? (note.TimeSeconds + note.DurationSeconds)
                    : (note.TimeSeconds + HitWindowSeconds);

                if (currentTime > missTime)
                {
                    note.IsHit = true;
                    BreakComboIfPositive(scoreMgr, animation);
                }
            }
        }

        public static void HandleKeyDown(BmsChart chart, double currentTime, int laneIdx, ScoreManager scoreMgr, AnimationManager animation, AudioManager audioMgr)
        {
            if (chart == null || laneIdx < 0 || laneIdx > 6) return;

            animation.KeyHitTimers[laneIdx] = 0.12f;

            BmsNote? target = FindEarliestPlayableNote(chart, laneIdx);
            if (target == null || Math.Abs(currentTime - target.TimeSeconds) > HitWindowSeconds) return;

            if (target.IsLongNote)
            {
                target.IsHolding = true;
                animation.LaneHolding[laneIdx] = true;
            }
            else
            {
                target.IsHit = true;
            }

            animation.LightTimers[laneIdx] = 0.100f;
            animation.HitEffectTimers[laneIdx] = 0.15f;
            RecordNoteHit(target, scoreMgr, animation, audioMgr);
        }

        private static BmsNote? FindEarliestPlayableNote(BmsChart chart, int laneIdx)
        {
            BmsNote? target = null;
            double minTime = double.MaxValue;
            foreach (var note in chart.Notes)
            {
                if (note.Lane == laneIdx + 1 && !note.IsHit && !note.IsHolding && note.TimeSeconds < minTime)
                {
                    minTime = note.TimeSeconds;
                    target = note;
                }
            }
            return target;
        }

        public static void HandleKeyHold(BmsChart chart, double currentTime, int laneIdx, ScoreManager scoreMgr, AnimationManager animation, AudioManager? audioMgr = null)
        {
            if (chart == null || laneIdx < 0 || laneIdx > 6) return;

            foreach (var note in chart.Notes)
            {
                if (note.Lane != laneIdx + 1 || !note.IsHolding) continue;

                animation.LaneHolding[laneIdx] = true;
                animation.KeyHitTimers[laneIdx] = 0.1f;

                if (currentTime >= note.TimeSeconds + note.DurationSeconds)
                {
                    note.IsHolding = false;
                    note.IsHit = true;
                    scoreMgr.AddHit();
                    animation.TriggerJudge();
                    animation.TriggerCombo();
                    animation.LaneHolding[laneIdx] = false;
                    animation.HitEffectTimers[laneIdx] = 0.15f;
                }
            }
        }

        public static void HandleKeyUp(BmsChart chart, double currentTime, int laneIdx, ScoreManager scoreMgr, AnimationManager animation, AudioManager? audioMgr = null)
        {
            if (chart == null || laneIdx < 0 || laneIdx > 6) return;

            foreach (var note in chart.Notes)
            {
                if (note.Lane != laneIdx + 1 || !note.IsHolding) continue;

                note.IsHolding = false;
                note.IsHit = true;
                animation.LaneHolding[laneIdx] = false;

                if (currentTime < note.TimeSeconds + note.DurationSeconds - EarlyReleaseToleranceSeconds)
                {
                    BreakComboIfPositive(scoreMgr, animation);
                }
                else
                {
                    scoreMgr.AddHit();
                    animation.TriggerJudge();
                    animation.TriggerCombo();
                    animation.HitEffectTimers[laneIdx] = 0.15f;
                }
            }
        }

        private static void RecordNoteHit(BmsNote note, ScoreManager scoreMgr, AnimationManager animation, AudioManager audioMgr)
        {
            scoreMgr.AddHit();
            animation.TriggerJudge();
            animation.TriggerCombo();
            if (audioMgr.IsKeySoundEnabled && note.SoundIndex >= 0)
            {
                audioMgr.PlayKeysound(note.SoundIndex, note.Volume, note.Pan);
            }
        }

        private static void BreakComboIfPositive(ScoreManager scoreMgr, AnimationManager animation)
        {
            if (scoreMgr.Combo > 0)
            {
                scoreMgr.BreakCombo();
                animation.StopCombo();
            }
        }
    }
}
