using System.Globalization;
using System.Net;
using System.Text;
using System.Threading.Channels;
using Molly.Core.ModIo;

namespace Molly.Core.Steam;

// Only the headless game session can start this service. A request is a filename, never a URL or command.
internal static class LobbyModLookup
{
    internal const int MaxTitles = 256;
    internal const string SlotRoot = "MollyLobby";
    internal const string ReplyType = "MollyLobbyReply_C";
    internal const string Ready = "ready";
    internal const string Request = "request-";
    internal const string Reply = "reply-";

    internal static async Task RunAsync(SteamInstallation installation, ModIoClientFactory factory, CancellationToken token)
    {
        var saved = Path.GetFullPath(Path.Combine(installation.PackageDirectory, "..", "..", "Saved"));
        try
        {
            using var client = await factory.TryOpenAsync().ConfigureAwait(false);
            if (client is null) return;
            await ServeAsync(saved, client, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Optional lookups must not interrupt Steam publication or the running game.
        }
    }

    internal static async Task ServeAsync(string saved, ModIoClient client, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var slots = Path.Combine(saved, "SaveGames");
        var folder = Path.Combine(slots, SlotRoot);
        if (!Directory.Exists(saved) || IsLink(saved) || IsLink(slots) || IsLink(folder)) return;
        Directory.CreateDirectory(folder);
        if (IsLink(slots) || IsLink(folder)) return;
        var ready = Path.Combine(folder, Ready + ".sav");
        var queue = Channel.CreateBounded<int>(new BoundedChannelOptions(MaxTitles) { SingleReader = true });
        using var watcher = new FileSystemWatcher(folder, Request + "*.sav") { NotifyFilter = NotifyFilters.FileName };
        watcher.Created += (_, args) =>
        {
            if (TryReadId(args.Name, Request, out int id)) queue.Writer.TryWrite(id);
        };
        watcher.Error += (_, _) => queue.Writer.TryComplete();
        ClearSession(folder);
        try
        {
            watcher.EnableRaisingEvents = true;
            using (new FileStream(ready, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { }
            var seen = new OrderedDictionary<int, bool>();
            while (await queue.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                // All rows for one hover arrive together. Only issue a single filtered metadata request.
                await Task.Delay(150, token).ConfigureAwait(false);
                var batch = new List<long>();
                while (batch.Count < 50 && queue.Reader.TryRead(out int id))
                    if (seen.TryAdd(id, true)) batch.Add(id);
                if (batch.Count == 0) continue;
                if (IsLink(saved) || IsLink(slots) || IsLink(folder)) return;
                while (seen.Count > MaxTitles)
                {
                    var oldest = seen.GetAt(0).Key.ToString(CultureInfo.InvariantCulture);
                    File.Delete(Path.Combine(folder, Reply + oldest + ".sav"));
                    File.Delete(Path.Combine(folder, Request + oldest + ".sav"));
                    seen.RemoveAt(0);
                }
                await ResolveAsync(folder, batch, client, token).ConfigureAwait(false);
            }
        }
        finally
        {
            watcher.EnableRaisingEvents = false;
            if (!IsLink(saved) && !IsLink(slots) && !IsLink(folder)) ClearSession(folder);
        }
    }

    private static async Task ResolveAsync(string folder, List<long> ids, ModIoClient client, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var lookup = client.CreateBatchLookup(ids);
            foreach (var id in ids)
            {
                ModIoMod mod;
                try { mod = await lookup(id, timeout.Token).ConfigureAwait(false); }
                catch (ModIoException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) { continue; }
                if (mod.Id != id || IsLink(folder)) continue;
                string path = Path.Combine(folder, Reply + id.ToString(CultureInfo.InvariantCulture) + ".sav");
                string temporary = path + $".{Guid.NewGuid():N}.tmp";
                try
                {
                    await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        await stream.WriteAsync(EncodeTitle(mod.Name), timeout.Token).ConfigureAwait(false);
                    File.Move(temporary, path);
                }
                finally { File.Delete(temporary); }
            }
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException)
        {
            // The numeric label stays visible on private, offline or rate-limited results.
        }
    }

    private static bool IsLink(string path) => new DirectoryInfo(path).LinkTarget is not null;

    internal static bool TryReadId(string? file, string prefix, out int id)
    {
        id = 0;
        if (file is null || !file.StartsWith(prefix, StringComparison.Ordinal) || !file.EndsWith(".sav", StringComparison.Ordinal))
            return false;
        var digits = file.AsSpan(prefix.Length, file.Length - prefix.Length - 4);
        return digits.Length is > 0 and <= 10 && digits[0] != '0' &&
            int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;
    }

    private static void ClearSession(string folder)
    {
        foreach (var path in Directory.EnumerateFiles(folder, "*.sav"))
        {
            var name = Path.GetFileName(path);
            if ((name == Ready + ".sav" || TryReadId(name, Request, out _) || TryReadId(name, Reply, out _)) &&
                !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) File.Delete(path);
        }
    }

    // UE4.27 tagged SaveGame archive for the one-field reply class in the generated tooltip package.
    // Nothing from an incoming file is deserialized or copied to the response.
    internal static byte[] EncodeTitle(string title)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes);
        writer.Write("GVAS"u8);
        writer.Write(2);
        writer.Write(522);
        writer.Write((ushort)4);
        writer.Write((ushort)27);
        writer.Write((ushort)2);
        writer.Write(0);
        writer.Write(0);
        writer.Write(3);
        writer.Write(0);
        Ascii("/Game/UI/Modding/ITM_Modding_ToolTip_Entry." + ReplyType);
        Ascii("Title");
        Ascii("StrProperty");
        var clean = new string(title.Where(c => !char.IsControl(c) && !char.IsSurrogate(c)).Take(96).ToArray()).Trim();
        byte[] text = Encoding.Unicode.GetBytes(clean + "\0");
        writer.Write(sizeof(int) + text.Length);
        writer.Write(0);
        writer.Write((byte)0);
        writer.Write(-text.Length / 2);
        writer.Write(text);
        Ascii("None");
        return bytes.ToArray();

        void Ascii(string value)
        {
            writer.Write(value.Length + 1);
            writer.Write(Encoding.ASCII.GetBytes(value));
            writer.Write((byte)0);
        }
    }
}
