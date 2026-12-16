using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using PCMonitor.Agent.Native;

namespace PCMonitor.Agent;

/// <summary>A plan read from disk, the raw bytes as received from the hub, and which file it came from.</summary>
internal sealed record SavedPlan(Plan Plan, byte[] Bytes, string File);

/// <summary>
/// The agent's files in the locked data folder (docs/decisions/0003-agent-local-state.md). Every write is atomic: a
/// temporary file in the same folder is written and flushed to disk, then moved over the old one, so a power cut leaves
/// either the old file or the new one, never half of one.
/// </summary>
internal sealed class StateStore(string folder)
{
    public const string PairingFile = "pairing.json";
    public const string PlanFile = "plan.json";
    public const string PreviousPlanFile = "plan.previous.json";
    public const string RequestFile = "pair-request.json";
    public const string ResultFile = "pair-result.json";
    public const string TempSuffix = ".tmp";

    /// <summary>The largest file the agent reads, so a broken file can't use up memory.</summary>
    public const int MaxFileBytes = 1024 * 1024;

    // Whether plan.json on disk is a good plan. A broken one is never moved into the backup slot.
    private bool _planFileGood;

    public string Folder { get; } = folder;

    private string PathOf(string name) => Path.Combine(Folder, name);

    // ---------- the plan ----------

    /// <summary>
    /// The saved plan: <c>plan.json</c>, or the previous good copy if that can't be read. <paramref name="problems"/>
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
        byte[]? bytes;
        try
        {
            bytes = ReadSmall(PathOf(name));
        }
        catch (IOException e)
        {
            problems.Add($"{name} couldn't be read ({e.GetType().Name})");
            return null;
        }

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
        if (_planFileGood && File.Exists(PathOf(PlanFile)))
        {
            Move(PathOf(PlanFile), PathOf(PreviousPlanFile));
        }

        Move(temp, PathOf(PlanFile));
        _planFileGood = true;
    }

    // ---------- pairing ----------

    public Pairing? LoadPairing(out string? problem)
    {
        problem = null;
        byte[]? bytes;
        try
        {
            bytes = ReadSmall(PathOf(PairingFile));
        }
        catch (IOException e)
        {
            problem = $"{PairingFile} couldn't be read ({e.GetType().Name})";
            return null;
        }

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

    // ---------- requests from an administrator ----------

    /// <summary>
    /// Takes the administrator's request, if there is one, and deletes it straight away, so a pairing code never stays
    /// on disk, even if pairing then fails. Returns null if there was none. A request that can't be read is still
    /// deleted, and <paramref name="problem"/> says so.
    /// </summary>
    public PairRequest? TakeRequest(out string? problem)
    {
        problem = null;
        var path = PathOf(RequestFile);
        if (!File.Exists(path))
        {
            return null;
        }

        byte[]? bytes;
        try
        {
            bytes = ReadSmall(path);
        }
        catch (IOException e)
        {
            problem = $"the request couldn't be read ({e.GetType().Name})";
            bytes = null;
        }
        finally
        {
            File.Delete(path);
        }

        if (bytes is null)
        {
            problem ??= "the request was empty";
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

    public void WriteResult(PairResult result) =>
        WriteAtomic(ResultFile, JsonSerializer.SerializeToUtf8Bytes(result, AgentJson.Default.PairResult));

    /// <summary>Removes temporary files left by a power cut in the middle of a save.</summary>
    public void RemoveLeftovers()
    {
        foreach (var temp in Directory.EnumerateFiles(Folder, "*" + TempSuffix))
        {
            File.Delete(temp);
        }
    }

    // ---------- atomic writes ----------

    public void WriteAtomic(string name, byte[] bytes) => Move(WriteTemp(name, bytes), PathOf(name));

    private string WriteTemp(string name, byte[] bytes)
    {
        var temp = PathOf(name + TempSuffix);
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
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
            throw new IOException($"Couldn't replace {Path.GetFileName(to)}", new Win32Exception(Marshal.GetLastPInvokeError()));
        }
    }

    /// <summary>Reads a file of at most <see cref="MaxFileBytes"/>, or returns null if there is none.</summary>
    private static byte[]? ReadSmall(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaxFileBytes)
            {
                throw new IOException("The file is too large");
            }

            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return bytes;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    // Windows PowerShell 5.1 can write a byte-order mark; JSON readers don't expect one.
    private static ReadOnlySpan<byte> SkipBom(ReadOnlySpan<byte> bytes) =>
        bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? bytes[3..] : bytes;
}
