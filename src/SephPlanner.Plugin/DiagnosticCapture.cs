#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using SephPlanner.Core.Extensions;
using SephPlanner.Core.Model;
using SephPlanner.Core.Runtime;

namespace SephPlanner.Plugin
{
    internal sealed class DiagnosticCapture
    {
        public Guid Id { get; } = Guid.NewGuid();
        public string DirectoryPath { get; }
        public bool HasFailures { get; private set; }
        public Dictionary<string, string> Files { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _status = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _partial = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly DiagnosticText _text;
        private readonly Action<object> _log;
        private readonly string _dataDirectory;

        public DiagnosticCapture(DiagnosticText text, Action<object> log, string? dataDirectory = null)
        {
            _text = text;
            _log = log;
            _dataDirectory = dataDirectory ?? PlannerData.DataDirectory;
            DirectoryPath = Path.Combine(_dataDirectory, "reports", Id.ToString("N"));
            Directory.CreateDirectory(DirectoryPath);
        }

        public void Collect(string name, Func<string?> write, bool legacy = false)
        {
            try
            {
                var path = write();
                if (path == null)
                {
                    _status[name] = "이번 수집에 자료가 없습니다.";
                    return;
                }
                var content = File.ReadAllText(path);
                // 스냅샷과 재현 자료는 글 전체에 정규식을 걸지 않는다. 재현 자료는 본문 해시를 싣고 있어 한 글자만 바뀌어도
                // 읽히지 않는다. 자유 글 칸은 직렬화하기 전에 가린다(WriteReplayCopy). 스냅샷에는 게임 자료뿐이다.
                Files.Add(name, name == "inventory-dump.txt" ? _text.Redact(content) : content);
                _status[name] = _partial.TryGetValue(name, out var partial)
                    ? "저장됨 (일부 실패: " + partial + ")"
                    : "저장됨";
                if (legacy) File.Copy(path, Path.Combine(_dataDirectory, name), true);
            }
            catch (Exception ex)
            {
                HasFailures = true;
                _status[name] = _text.Redact("저장 실패: " + ex.Message);
                _log("진단 " + name + " 저장 실패: " + ex);
            }
        }

        /// <summary>
        /// 파일은 저장됐지만 일부가 빠졌다. <see cref="Collect"/> 가 "저장됨" 으로 덮어쓰지 않도록
        /// 따로 들고 있다가 합친다 - 요약만 보는 사람에게 부분 실패가 보이지 않으면 없는 일이 된다.
        /// </summary>
        public void Warn(string name, string message)
        {
            HasFailures = true;
            var text = _text.Redact(message);
            _partial[name] = _partial.TryGetValue(name, out var existing) ? existing + " / " + text : text;
        }

        public void Finish(string producer, ReplayPreferences preferences, DiagnosticNote? note = null, object? incident = null, string? incidentLog = null,
            IReadOnlyList<ExtensionStamp>? extensions = null)
        {
            note ??= DiagnosticNote.None;
            RedactValueText(preferences.CharmValues);
            Files["sephplanner.log"] = incidentLog ?? _text.Snapshot();
            Files["report.json"] = JsonConvert.SerializeObject(new
            {
                Version = DiagnosticArchive.SchemaVersion,
                ReportId = Id.ToString("N"),
                CapturedUtc = DateTime.UtcNow.ToString("O"),
                Producer = producer,
                Incident = incident,
                CoreBuild = PlanReplay.CurrentCoreBuild,
                // 사용자가 직접 적은 것이다. 가리지 않고 그대로 보낸다.
                Note = note.IsEmpty ? null : new { note.Category, note.CategoryLabel, note.Text },
                CurrentPreferences = preferences,
                // 확장이 바꾼 값어치 표는 재현 자료에 통째로 있다. 여기서는 제보가 확장 때문인지 가를 단서만 남긴다.
                Extensions = extensions is { Count: > 0 } ? RedactExtensions(extensions, out _) : null,
                Collection = _status,
            }, Formatting.Indented);
            File.WriteAllText(Path.Combine(DirectoryPath, "report.json"), Files["report.json"]);
            File.WriteAllText(Path.Combine(DirectoryPath, "sephplanner.log"), Files["sephplanner.log"]);
        }

        /// <summary>
        /// 보낼 재현 자료를 이 진단 폴더에 쓴다. 자유 글 칸(최근 오류 문장, 확장 모드가 얹은 글, 값어치 표의 메모·꼬리표·근거)만
        /// 직렬화 전에 가리므로 본문 해시가 가린 본문 위에서 계산된다. 값어치 표의 글은 계산과 지문에 들지 않아 가려도 재현된다.
        /// 가릴 것이 없으면 원본과 같으므로 수 MB 를 메인 스레드에서 다시 직렬화하지 않고 복사한다.
        /// </summary>
        public string WriteReplayCopy(PlanReplay replay, string original)
        {
            var path = Path.Combine(DirectoryPath, "plan.replay");
            var error = _text.Redact(replay.LatestError);
            var extensionsChanged = false;
            var extensions = replay.Extensions == null ? null : RedactExtensions(replay.Extensions, out extensionsChanged);
            var valuesChanged = RedactValueText(replay.Preferences?.CharmValues);
            if (error == replay.LatestError && !extensionsChanged && !valuesChanged)
            {
                File.Copy(original, path);
                return path;
            }
            replay.LatestError = error;
            replay.Extensions = extensions;
            PlanReplayFile.Write(path, JsonConvert.SerializeObject(replay, Formatting.Indented));
            return path;
        }

        private bool RedactValueText(CharmValueFile? values)
        {
            if (values?.Charms == null) return false;
            var changed = false;
            foreach (var entry in values.Charms)
            {
                if (entry == null) continue;
                var note = _text.Redact(entry.Note ?? "");
                if (note != (entry.Note ?? ""))
                {
                    entry.Note = note;
                    changed = true;
                }
                changed |= RedactAll(entry.Tags);
                changed |= RedactAll(entry.Sources);
            }
            return changed;
        }

        private bool RedactAll(List<string>? texts)
        {
            if (texts == null) return false;
            var changed = false;
            for (var i = 0; i < texts.Count; i++)
            {
                var redacted = _text.Redact(texts[i] ?? "");
                if (redacted == (texts[i] ?? "")) continue;
                texts[i] = redacted;
                changed = true;
            }
            return changed;
        }

        private List<ExtensionStamp> RedactExtensions(IReadOnlyList<ExtensionStamp> extensions, out bool changed)
        {
            var any = false;
            string Redact(string text)
            {
                var redacted = _text.Redact(text);
                any |= redacted != text;
                return redacted;
            }

            var result = new List<ExtensionStamp>(extensions.Count);
            foreach (var stamp in extensions)
            {
                ExtensionNotes? notes = null;
                if (stamp.Notes != null)
                {
                    notes = new ExtensionNotes();
                    foreach (var line in stamp.Notes.Lines) notes.Lines.Add(Redact(line));
                    foreach (var pair in stamp.Notes.Candidates)
                    {
                        notes.Candidates[pair.Key] = new CandidateNote
                        {
                            Tag = Redact(pair.Value.Tag),
                            Description = Redact(pair.Value.Description),
                        };
                    }
                }
                result.Add(new ExtensionStamp
                {
                    Id = Redact(stamp.Id),
                    Version = Redact(stamp.Version),
                    Disabled = stamp.Disabled,
                    Notes = notes,
                });
            }
            changed = any;
            return result;
        }
    }
}
