using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SephPlanner.Core.Runtime;

namespace SephPlanner.Diagnostics;

public enum DiagnosticSaveResult { Created, Duplicate, Conflict, Full, SourceFull }
/// <summary>
/// 목록 한 줄. <paramref name="Category"/>와 <paramref name="Note"/>는 사용자가 F10 에서 직접
/// 적어 보낸 것이며, 적지 않았으면 빈 문자열이다. 압축을 풀지 않고도 무슨 제보인지 읽으려고
/// 목록에 함께 싣는다.
/// </summary>
public sealed record DiagnosticStoredReport(
    string ReportId, DateTime ReceivedUtc, long Bytes, string Category = "", string Note = "");

public sealed class DiagnosticStore : IDisposable
{
    private readonly DiagnosticServerOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);
    // 보낸 곳을 디스크에 남기면 동의 창이 알리지 않은 자료를 14일 쥐게 된다. 그래서 메모리에만 두고,
    // 다시 시작하면 그 전 제보는 어느 곳의 몫에도 들지 않는다.
    private readonly Dictionary<Guid, string> _sources = new();
    private readonly ConcurrentDictionary<Guid, (string Category, string Note)> _notes = new();
    private readonly DiagnosticHealth? _health;

    public DiagnosticStore(DiagnosticServerOptions options, DiagnosticHealth? health = null)
    {
        _options = options;
        _health = health;
        Directory.CreateDirectory(options.StorageDirectory);
        foreach (var file in new DirectoryInfo(options.StorageDirectory).EnumerateFiles("*.upload"))
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out _)) file.Delete();
    }

    public async Task<DiagnosticSaveResult> SaveAsync(Guid id, string expectedHash, Stream input, string source, CancellationToken cancellation)
    {
        var temporary = Path.Combine(_options.StorageDirectory, Guid.NewGuid().ToString("N") + ".upload");
        try
        {
            long total = 0;
            (string Category, string Note) summary;
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 8192, true))
            {
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[8192];
                int read;
                while ((read = await input.ReadAsync(buffer, cancellation)) != 0)
                {
                    total += read;
                    if (total > DiagnosticArchive.MaximumArchiveBytes) throw new InvalidDataException("진단 압축 파일이 너무 큽니다.");
                    hasher.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellation);
                }
                if (Convert.ToHexStringLower(hasher.GetHashAndReset()) != expectedHash)
                    throw new InvalidDataException("진단 자료의 해시가 다릅니다.");
                await output.FlushAsync(cancellation);
                output.Position = 0;
                var header = Header(DiagnosticArchive.ReadEntries(output)["report.json"]);
                if (header.Version != DiagnosticArchive.SchemaVersion || header.ReportId != id.ToString("N"))
                    throw new InvalidDataException("진단 설명의 형식 또는 제보 번호가 다릅니다.");
                // 메모 길이를 서버에서도 지킨다. 500자 제한이 클라이언트에만 있으면 손으로 지은 요청 몇 건으로 관리자 목록이
                // 메모리를 다 쓴다. 분류 식별자는 모르는 값이어도 받는다 - 다음 판의 분류일 수 있다.
                if (header.Note is { } note && (note.Category?.Length > MaximumLabelLength || note.CategoryLabel?.Length > MaximumLabelLength ||
                                                note.Text?.Length > DiagnosticNote.MaximumTextLength))
                    throw new InvalidDataException("진단 메모의 형식 또는 길이가 올바르지 않습니다.");
                summary = header.Note is null
                    ? ("", "")
                    : (Shown(header.Note.CategoryLabel ?? "", MaximumLabelLength), Shown(header.Note.Text ?? "", DiagnosticNote.MaximumTextLength));
                output.Flush(true);
            }

            await _gate.WaitAsync(cancellation);
            try
            {
                var stored = DeleteExpired(out _);
                var destination = PathFor(id);
                if (File.Exists(destination))
                {
                    await using var existing = File.OpenRead(destination);
                    var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(existing, cancellation));
                    return hash == expectedHash ? DiagnosticSaveResult.Duplicate : DiagnosticSaveResult.Conflict;
                }
                var own = stored.Where(file => _sources.TryGetValue(IdOf(file), out var owner) && owner == source).ToArray();
                if (own.Length >= _options.MaximumReportsPerSource || own.Sum(file => file.Length) + total > _options.MaximumStorageBytesPerSource)
                    return DiagnosticSaveResult.SourceFull;
                if (stored.Count >= _options.MaximumReports || stored.Sum(file => file.Length) + total > _options.MaximumStorageBytes)
                    return DiagnosticSaveResult.Full;
                File.Move(temporary, destination);
                _sources[id] = source;
                _notes[id] = summary;
                return DiagnosticSaveResult.Created;
            }
            finally { _gate.Release(); }
        }
        finally
        {
            try
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            catch (IOException)
            {
                // 임시 파일 삭제 실패로 원본 예외나 응답이 가려지지 않게 한다. 재시작 시 *.upload 정리가 수거한다.
            }
        }
    }

    public async Task<IReadOnlyList<DiagnosticStoredReport>> ListAsync(int offset, CancellationToken cancellation)
    {
        FileInfo[] page;
        await _gate.WaitAsync(cancellation);
        try
        {
            page = DeleteExpired(out _).OrderByDescending(file => file.LastWriteTimeUtc).ThenBy(file => file.Name, StringComparer.Ordinal)
                .Skip(offset).Take(100).ToArray();
        }
        finally { _gate.Release(); }
        // 메모는 잠금 밖에서 읽는다. 캐시된 항목은 압축을 다시 풀지 않는다.
        var rows = new List<DiagnosticStoredReport>(page.Length);
        foreach (var file in page)
        {
            cancellation.ThrowIfCancellationRequested();
            var id = IdOf(file);
            var (category, note) = _notes.TryGetValue(id, out var cached)
                ? cached
                : await ReadAndCacheNoteAsync(id, file, cancellation);
            rows.Add(new DiagnosticStoredReport(Path.GetFileNameWithoutExtension(file.Name), file.LastWriteTimeUtc, file.Length, category, note));
        }
        return rows;
    }

    public async Task<byte[]?> ReadAsync(Guid id, CancellationToken cancellation)
    {
        await _gate.WaitAsync(cancellation);
        try
        {
            DeleteExpired(out _);
            var path = PathFor(id);
            return File.Exists(path) ? await File.ReadAllBytesAsync(path, cancellation) : null;
        }
        finally { _gate.Release(); }
    }

    public async Task<Stream?> ReadStreamAsync(Guid id, CancellationToken cancellation)
    {
        await _gate.WaitAsync(cancellation);
        try
        {
            DeleteExpired(out _);
            var path = PathFor(id);
            if (!File.Exists(path)) return null;
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 8192, useAsync: true);
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken cancellation)
    {
        await _gate.WaitAsync(cancellation);
        try
        {
            var path = PathFor(id);
            if (!File.Exists(path)) return false;
            File.Delete(path);
            _sources.Remove(id);
            _notes.TryRemove(id, out _);
            return true;
        }
        finally { _gate.Release(); }
    }

    public async Task PruneAsync(CancellationToken cancellation)
    {
        await _gate.WaitAsync(cancellation);
        try
        {
            DeleteExpired(out var failure);
            if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// 설명 파일에서 사용자 메모만 꺼낸다. 목록을 그리다가 자료 하나가 상했다고 목록 전체가
    /// 실패하면 나머지 제보까지 못 본다. 읽지 못한 줄은 메모 없이 보여 준다.
    /// 삭제와 충돌하지 않게 <see cref="FileShare.Delete"/> 를 열고, 캐시 적재는 잠금 안에서 파일이 아직 같은 것일 때만 한다.
    /// </summary>
    private async Task<(string Category, string Note)> ReadAndCacheNoteAsync(Guid id, FileInfo file, CancellationToken cancellation)
    {
        var expectedWrite = file.LastWriteTimeUtc;
        (string Category, string Note) result;
        try
        {
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var note = Header(DiagnosticArchive.ReadReport(stream)).Note;
            result = note is null
                ? ("", "")
                : (Shown(note.CategoryLabel ?? "", MaximumLabelLength), Shown(note.Text ?? "", DiagnosticNote.MaximumTextLength));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or DecoderFallbackException)
        {
            return ("", "");
        }

        await _gate.WaitAsync(cancellation);
        try
        {
            var path = PathFor(id);
            if (File.Exists(path) && File.GetLastWriteTimeUtc(path) == expectedWrite)
                _notes[id] = result;
        }
        finally { _gate.Release(); }
        return result;
    }

    /// <summary>
    /// 설명 파일에서 서버가 보는 칸만 읽는다. 문서 전체를 <see cref="JsonDocument"/>로 펴면 값싼 토큰을 빽빽이 채운
    /// 설명 하나가 수백 MB 를 쓴다. 이 방식은 나머지 값을 건너뛰며 문법만 검사한다.
    /// </summary>
    private static ReportHeader Header(byte[] report) =>
        JsonSerializer.Deserialize<ReportHeader>(report) ?? throw new InvalidDataException("진단 설명이 비었습니다.");

    private sealed record ReportHeader(int? Version, string? ReportId, ReportNote? Note);
    private sealed record ReportNote(string? Category, string? CategoryLabel, string? Text);

    // 화면의 분류 이름은 열 자 안팎이다. 다음 판이 분류를 더해도 거절하지 않을 만큼 넉넉히 둔다.
    private const int MaximumLabelLength = 64;

    /// <summary>
    /// 제한을 두기 전에 받은 자료도 목록에 실리므로 읽을 때도 자른다. 제어문자는 관리자가 터미널로 목록을
    /// 읽을 때 화면을 조작할 수 있어 줄바꿈만 남기고 공백으로 바꾼다.
    /// </summary>
    private static string Shown(string text, int maximum)
    {
        var length = Math.Min(text.Length, maximum);
        if (length == 0) return "";
        if (length < text.Length && char.IsHighSurrogate(text[length - 1])) length--;
        var builder = new StringBuilder(length);
        foreach (var character in text.AsSpan(0, length))
            builder.Append(char.IsControl(character) && character != '\n' ? ' ' : character);
        return builder.ToString();
    }

    private string PathFor(Guid id) => Path.Combine(_options.StorageDirectory, id.ToString("N") + ".zip");
    private static Guid IdOf(FileInfo file) => Guid.ParseExact(Path.GetFileNameWithoutExtension(file.Name), "N");
    private IEnumerable<FileInfo> StoredFiles() => new DirectoryInfo(_options.StorageDirectory).EnumerateFiles("*.zip")
        .Where(file => Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out _));

    /// <summary>
    /// 하나를 못 지워도 나머지는 지우고, 업로드·목록·조회도 멈추지 않는다. 정리 실패로 요청이 모두 500 이면 서버가 멎은
    /// 것과 같다. 실패는 <c>/health</c> 가 알리고, 정리에 성공하면 곧바로 거둔다.
    /// </summary>
    private List<FileInfo> DeleteExpired(out Exception? failure)
    {
        var before = DateTime.UtcNow.AddDays(-_options.RetentionDays);
        failure = null;
        var remaining = new List<FileInfo>();
        foreach (var file in StoredFiles().ToArray())
        {
            if (file.LastWriteTimeUtc >= before)
            {
                remaining.Add(file);
                continue;
            }
            try
            {
                file.Delete();
                var id = IdOf(file);
                _sources.Remove(id);
                _notes.TryRemove(id, out _);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failure ??= exception;
                remaining.Add(file);
            }
        }
        if (_health is not null) _health.Failure = failure is null ? null : DiagnosticHealth.PruneFailure;
        return remaining;
    }

    public void Dispose() => _gate.Dispose();
}
