using System.Formats.Tar;

namespace TopstToolkit.Core.Board;

/// <summary>What "보드로 보내기" put on the board.</summary>
/// <param name="RemoteDir">The folder on the board, as the board names it ("/home/root/onnxruntime").</param>
/// <param name="Files">The files sent (folders not counted).</param>
/// <param name="Bytes">Their size together.</param>
public sealed record BoardSendResult(string RemoteDir, int Files, long Bytes);

/// <summary>How far a send is: bytes of the archive sent so far, of all of it.</summary>
public readonly record struct BoardSendProgress(long Sent, long Total);

/// <summary>
/// "보드로 보내기" on 7 내보내기 (the user's request of 2026-12-08): an exported folder goes to the connected board the way
/// the README's <c>scp -r folder/ root@&lt;보드 IP&gt;:/home/root</c> puts it there: under its own name in the home folder
/// of the board's user (<c>$HOME</c>, /home/root on a TOPST board). Files of the same name are replaced, other files in
/// that folder stay. One connection: an uncompressed tar through ssh's stdin, unpacked as it arrives (the board has GNU
/// tar; the files are models and small scripts, so packing gains little).
/// </summary>
public static class BoardSend
{
    private const UnixFileMode FileMode644 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    private const UnixFileMode DirMode755 = FileMode644 | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    /// <summary>
    /// Writes the folder as a tar whose names start with the folder's own name ("onnxruntime/", "onnxruntime/run_example.py"):
    /// folders before what is in them, files as plain files of mode 644 with their own times.
    /// </summary>
    /// <returns>The files written and their size together.</returns>
    public static (int Files, long Bytes) WriteTar(string folder, string tarFile)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var name = Path.GetFileName(folder);
        var (files, bytes) = (0, 0L);
        using var output = new FileStream(tarFile, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
        using var tar = new TarWriter(output, TarEntryFormat.Ustar, leaveOpen: false);
        Add(folder, name);
        return (files, bytes);

        void Add(string dir, string entryName)
        {
            tar.WriteEntry(new UstarTarEntry(TarEntryType.Directory, entryName + "/")
            {
                Mode = DirMode755,
                ModificationTime = Directory.GetLastWriteTimeUtc(dir),
            });
            foreach (var file in Directory.EnumerateFiles(dir).Order(StringComparer.Ordinal))
            {
                using var data = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
                tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, entryName + "/" + Path.GetFileName(file))
                {
                    Mode = FileMode644,
                    ModificationTime = File.GetLastWriteTimeUtc(file),
                    DataStream = data,
                });
                files++;
                bytes += data.Length;
            }
            foreach (var sub in Directory.EnumerateDirectories(dir).Order(StringComparer.Ordinal))
                Add(sub, entryName + "/" + Path.GetFileName(sub));
        }
    }

    /// <summary>
    /// The board's side: makes the destination when it is missing, unpacks stdin there and names the folder it filled
    /// ("sent /home/root/onnxruntime").
    /// </summary>
    /// <param name="name">The folder's name, the first part of every name in the archive.</param>
    /// <param name="into">The folder on the board to unpack into; null for the home folder of the board's user.</param>
    public static string ReceiveScript(string name, string? into) =>
        "set -e\n" +
        $"d={(into is null ? "\"$HOME\"" : SshClient.Quote(into))}\n" +
        "mkdir -p \"$d\"\n" +
        "tar -xf - -C \"$d\"\n" +
        $"cd \"$d\"/{SshClient.Quote(name)}\n" +
        "echo \"sent $(pwd)\"\n";

    /// <summary>Sends the folder to the board (see the class). The archive is made in the PC's temp folder and removed after.</summary>
    /// <param name="into">The folder on the board to unpack into; null for the home folder of the board's user (what the README says).</param>
    /// <exception cref="BoardException">The board could not be reached, or could not unpack (its own words in <see cref="BoardException.Detail"/>).</exception>
    public static async Task<BoardSendResult> SendAsync(SshClient ssh, string folder, string? into = null,
        IProgress<BoardSendProgress>? progress = null, CancellationToken ct = default)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)));
        var tar = Path.Combine(Path.GetTempPath(), $"topst-send-{Environment.ProcessId}-{Guid.NewGuid():N}.tar");
        try
        {
            var (files, bytes) = await Task.Run(() => WriteTar(folder, tar), ct).ConfigureAwait(false);
            var total = new FileInfo(tar).Length;
            progress?.Report(new BoardSendProgress(0, total));
            var relay = progress is null ? null : new Relay<long>(sent => progress.Report(new BoardSendProgress(sent, total)));
            var result = await ssh.StreamAsync("sh -c " + SshClient.Quote(ReceiveScript(name, into)), tar, relay, TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
            var sent = result.StdOut.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("sent /", StringComparison.Ordinal));
            if (result.ExitCode != 0 || sent is null)
            {
                var said = (result.StdErr + "\n" + result.StdOut).Trim();
                throw new BoardException(BoardFailure.Command,
                    said.Contains("No space left", StringComparison.OrdinalIgnoreCase) ? "보드 저장 공간이 부족해요" : "보드에 파일을 풀지 못했어요", said);
            }
            return new BoardSendResult(sent["sent ".Length..], files, bytes);
        }
        finally
        {
            try
            {
                File.Delete(tar);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // a temp file; Windows cleans its temp folder
            }
        }
    }

    /// <summary>Hands on every report at once, on the thread that makes it (the caller's own progress decides where it lands).</summary>
    private sealed class Relay<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
