using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using PCMonitor.Agent.Native;

namespace PCMonitor.Agent;

/// <summary>A plan read from disk, the raw bytes as received from the hub, and which file it came from.</summary>
internal sealed record SavedPlan(Plan Plan, byte[] Bytes, string File);

/// <summary>
/// The agent's files in the locked data folder (docs/decisions/0003-agent-local-state.md and 0004). Every write is
/// atomic: a new temporary file in the same folder is written and flushed to disk, then moved over the old one, so a
/// power cut leaves either the old file or the new one, never half of one. Every read follows the owner rule
/// (<see cref="FileTrust"/>): a file that breaks it is ignored and reported, never read.
/// </summary>
internal sealed class StateStore(string folder, FileTrust? trust = null)
{
    public const string PairingFile = "pairing.json";
    public const string PlanFile = "plan.json";
    public const string PreviousPlanFile = "plan.previous.json";
    public const string RequestFile = "pair-request.json";
    public const string ResultFile = "pair-result.json";
    public const string TimeFile = "time.json";
    public const string EventsFile = "events.json";
    public const string ShownFile = "shown.json";
    public const string TempSuffix = ".tmp";

    /// <summary>The largest file the agent reads, so a broken file can't use up memory.</summary>
    public const int MaxFileBytes = 1024 * 1024;

    // Whether plan.json on disk is a good plan. A broken one is never moved into the backup slot.
    private bool _planFileGood;

    public string Folder { get; } = folder;

    public FileTrust Trust { get; } = trust ?? FileTrust.Default;

    private string PathOf(string name) => Path.Combine(Folder, name);

    // ---------- the plan ----------

    /// <summary>
    /// The saved plan: <c>plan.json</c>, or the previous good copy if that can't be used. <paramref name="problems"/>
    /// says what was wrong with any file that was there but couldn't be used.
    /// </summary>
    public SavedPlan? LoadPlan(out IReadOnlyList<string> problems)
    {
        var found = new List<string>();
        _planFileGood = false;
        var current = TryLoadPlan(PlanFile, found);
        if (current is not null)
        {
            _planFileGood = true;
            problems = found;
            return current;
        }

        problems = found;
        return TryLoadPlan(PreviousPlanFile, found);
    }

    private SavedPlan? TryLoadPlan(string name, List<string> problems)
    {
        var bytes = TryRead(name, problems);
        if (bytes is null)
        {
            return null;
        }

        var check = PlanCheck.Validate(bytes);
        if (check.Plan is null)
        {
            problems.Add($"{name} failed the check: {check.Problem}");
            return null;
        }

        return new SavedPlan(check.Plan, bytes, name);
    }

    /// <summary>
    /// Saves a plan that has passed <see cref="PlanCheck"/>, exactly as received. The current good copy becomes the
    /// previous one first. Between the two moves there is briefly no <c>plan.json</c>, and loading then falls back to
    /// the previous copy, so there is never a moment without a good plan on disk.
    /// </summary>
    public void SavePlan(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var temp = WriteTemp(PlanFile, bytes);
        if (_planFileGood && IsTrusted(PlanFile))
        {
            Move(PathOf(PlanFile), PathOf(PreviousPlanFile));
        }

        Move(temp, PathOf(PlanFile));
        _planFileGood = true;
    }

    // ---------- pairing ----------

    public Pairing? LoadPairing(out string? problem)
    {
        var problems = new List<string>();
        var bytes = TryRead(PairingFile, problems);
        problem = problems.FirstOrDefault();
        if (bytes is null)
        {
            return null;
        }

        Pairing? pairing;
        try
        {
            pairing = JsonSerializer.Deserialize(bytes, AgentJson.Default.Pairing);
        }
        catch (JsonException)
        {
            pairing = null;
        }

        if (pairing is null || pairing.AgentId <= 0 || !pairing.Address.IsValid || !Pin.IsValid(pairing.Pin)
            || !HubClient.TokenPattern().IsMatch(pairing.Token))
        {
            problem = $"{PairingFile} isn't a valid pairing";
            return null;
        }

        return pairing;
    }

    public void SavePairing(Pairing pairing) =>
        WriteAtomic(PairingFile, JsonSerializer.SerializeToUtf8Bytes(pairing, AgentJson.Default.Pairing));

    // ---------- the agent's own state: time, events, shown messages ----------

    /// <summary>Reads one of the agent's small JSON files, or null if it is missing, broken or breaks the owner rule.</summary>
    public T? Load<T>(string name, JsonTypeInfo<T> type, out string? problem)
        where T : class
    {
        var problems = new List<string>();
        var bytes = TryRead(name, problems);
        problem = problems.FirstOrDefault();
        if (bytes is null)
        {
            return null;
        }

        try
        {
            var value = JsonSerializer.Deserialize(bytes, type);
            if (value is null)
            {
                problem = $"{name} is empty";
            }

            return value;
        }
        catch (JsonException)
        {
            problem = $"{name} isn't valid";
            return null;
        }
    }

    public void Save<T>(string name, T value, JsonTypeInfo<T> type) =>
        WriteAtomic(name, JsonSerializer.SerializeToUtf8Bytes(value, type));

    // ---------- requests from an administrator ----------

    /// <summary>
    /// Takes the administrator's request, if there is one, and deletes it straight away, so a pairing code never stays
    /// on disk, even if pairing then fails. Returns null if there was none. A request that can't be used (unreadable,
    /// or breaking the owner rule) is still deleted, and <paramref name="problem"/> says why.
    /// </summary>
    public PairRequest? TakeRequest(out string? problem)
    {
        problem = null;
        var path = PathOf(RequestFile);
        if (!HasRequest())
        {
            return null;
        }

        var problems = new List<string>();
        byte[]? bytes;
        try
        {
            bytes = TryRead(RequestFile, problems);
        }
        finally
        {
            DeleteEntry(path);
        }

        if (bytes is null)
        {
            problem = problems.FirstOrDefault() ?? "the request was empty";
            return null;
        }

        try
        {
            var request = JsonSerializer.Deserialize(SkipBom(bytes), AgentJson.Default.PairRequest);
            if (request is null)
            {
                problem = "the request was empty";
            }

            return request;
        }
        catch (JsonException)
        {
            problem = "the request isn't valid";
            return null;
        }
    }

    /// <summary>Whether something is there under the request's name.</summary>
    public bool HasRequest()
    {
        var path = PathOf(RequestFile);
        return File.Exists(path) || Directory.Exists(path);
    }

    /// <summary>Deletes the request unread, so a code in it doesn't stay on disk.</summary>
    public void DiscardRequest()
    {
        if (HasRequest())
        {
            DeleteEntry(PathOf(RequestFile));
        }
    }

    public void WriteResult(PairResult result) =>
        WriteAtomic(ResultFile, JsonSerializer.SerializeToUtf8Bytes(result, AgentJson.Default.PairResult));

    /// <summary>Removes temporary files left by a power cut in the middle of a save (or put there by someone else).</summary>
    public void RemoveLeftovers()
    {
        foreach (var temp in Directory.EnumerateFileSystemEntries(Folder, "*" + TempSuffix))
        {
            DeleteEntry(temp);
        }
    }

    /// <summary>Whether a file is there and passes the owner rule.</summary>
    public bool IsTrusted(string name)
    {
        try
        {
            using var handle = Trust.OpenForReading(PathOf(name));
            return handle is not null;
        }
        catch (IOException)
        {
            return false;
        }
    }

    // ---------- reading and writing ----------

    /// <summary>
    /// Reads a file of at most <see cref="MaxFileBytes"/> that passes the owner rule. Returns null if there is none,
    /// or if it can't be used, adding why to <paramref name="problems"/>.
    /// </summary>
    private byte[]? TryRead(string name, List<string> problems)
    {
        try
        {
            using var handle = Trust.OpenForReading(PathOf(name));
            if (handle is null)
            {
                return null;
            }

            using var stream = new FileStream(handle, FileAccess.Read);
            if (stream.Length > MaxFileBytes)
            {
                problems.Add($"{name} is too large");
                return null;
            }

            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }
        catch (UntrustedFileException e)
        {
            problems.Add($"{name} was ignored: {e.Message}");
            return null;
        }
        catch (IOException e)
        {
            problems.Add($"{name} couldn't be read ({e.GetType().Name})");
            return null;
        }
    }

    public void WriteAtomic(string name, byte[] bytes) => Move(WriteTemp(name, bytes), PathOf(name));

    /// <summary>
    /// Writes a new temporary file with a name nothing else has (so nothing planted under that name is used), and the
    /// locked permissions set on it rather than inherited.
    /// </summary>
    private string WriteTemp(string name, byte[] bytes)
    {
        var temp = PathOf($"{name}.{Guid.NewGuid():N}{TempSuffix}");
        using (var handle = Trust.CreateNew(temp))
        using (var stream = new FileStream(handle, FileAccess.Write))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }

        return temp;
    }

    private static void Move(string from, string to)
    {
        if (!NativeMethods.MoveFileExW(from, to, NativeMethods.MoveFileReplaceExisting | NativeMethods.MoveFileWriteThrough))
        {
            var error = Marshal.GetLastPInvokeError();
            File.Delete(from);
            throw new IOException($"Couldn't replace {Path.GetFileName(to)}", new Win32Exception(error));
        }
    }

    /// <summary>Deletes a file, folder or link by name, never what a link points to.</summary>
    private static void DeleteEntry(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.Directory) != 0)
        {
            Directory.Delete(path, recursive: (attributes & FileAttributes.ReparsePoint) == 0);
        }
        else
        {
            File.Delete(path);
        }
    }

    // Windows PowerShell 5.1 can write a byte-order mark; JSON readers don't expect one.
    private static ReadOnlySpan<byte> SkipBom(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? bytes[3..] : bytes;
}
