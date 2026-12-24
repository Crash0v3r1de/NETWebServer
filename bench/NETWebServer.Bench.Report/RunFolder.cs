using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace NETWebServer.Bench.Report;

/// <summary>The results of one run. The layout is in <c>docs/benchmarks/README.md</c>.</summary>
public sealed class RunFolder
{
    public const string RunFile = "run.json";
    public const string RunsFile = "runs.jsonl";
    public const string EnvironmentFile = "environment.txt";

    private static readonly string[] Folders = ["histograms", "counters", "security", "config"];
    private static readonly string[] FinalFiles = ["report.md", "report.html", "summary.csv", RunsFile, RunFile, EnvironmentFile];

    private readonly List<RunRecord> _records;

    private RunFolder(string path, RunInfo info, List<RunRecord> records)
    {
        Path = path;
        Info = info;
        _records = records;
    }

    public string Path { get; }

    public RunInfo Info { get; private set; }

    public IReadOnlyList<RunRecord> Records => _records;

    /// <summary>What the security suites found, from <c>security/*.csv</c>.</summary>
    public IReadOnlyList<SecurityResult> Security => SecurityResult.ReadAll(System.IO.Path.Combine(Path, "security"));

    public static RunFolder Create(string path, RunInfo info)
    {
        Directory.CreateDirectory(path);
        foreach (string folder in Folders)
        {
            Directory.CreateDirectory(System.IO.Path.Combine(path, folder));
        }

        var result = new RunFolder(path, info, []);
        result.Write("security/README.txt", SecurityResult.FormatDescription);
        result.Write(RunsFile, "");
        result.SetInfo(info);
        return result;
    }

    public static RunFolder Open(string path)
    {
        RunInfo info = JsonSerializer.Deserialize(File.ReadAllText(System.IO.Path.Combine(path, RunFile)), RunJson.Default.RunInfo)
            ?? throw new InvalidDataException($"{path}: {RunFile} is empty");
        string runs = System.IO.Path.Combine(path, RunsFile);
        string text = File.ReadAllText(runs);

        // An interrupted run may have written half a line. That step is measured again.
        int complete = text.LastIndexOf('\n') + 1;
        if (complete < text.Length)
        {
            text = text[..complete];
            File.WriteAllText(runs, text);
        }

        List<RunRecord> records = [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize(line, RunJson.Default.RunRecord)!)];
        return new RunFolder(path, info, records);
    }

    public void Add(RunRecord record)
    {
        File.AppendAllText(System.IO.Path.Combine(Path, RunsFile), RunJson.Line(record) + "\n");
        _records.Add(record);
    }

    public void SetInfo(RunInfo info)
    {
        Info = info;
        Write(RunFile, JsonSerializer.Serialize(info, RunJson.Default.RunInfo) + "\n");
    }

    public void Write(string name, string text) => File.WriteAllText(System.IO.Path.Combine(Path, name), text, new UTF8Encoding(false));

    public string? Read(string name)
    {
        string path = System.IO.Path.Combine(Path, name);
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    /// <summary>One row per subject, scenario and metric.</summary>
    public string SummaryCsv()
    {
        var csv = new StringBuilder("scenario,subject,form,processors,step,metric,unit,tool,runs,mean,deviation,ci95_low,ci95_high,min,max\n");
        foreach (var group in ValidRepeats(_records)
            .GroupBy(r => (r.Scenario, r.Subject, r.Form, r.Processors, r.Step, r.Tool)))
        {
            foreach (string metric in group.SelectMany(r => r.Metrics.Keys).Distinct().Order(StringComparer.Ordinal))
            {
                Summary s = Summary.Of([.. group.Where(r => r.Metrics.ContainsKey(metric)).Select(r => r.Metrics[metric])])!;
                csv.Append(CultureInfo.InvariantCulture, $"{group.Key.Scenario},{group.Key.Subject},{group.Key.Form},{group.Key.Processors},{group.Key.Step},{metric},{Metric.Find(metric)?.Unit},{group.Key.Tool},")
                    .Append(CultureInfo.InvariantCulture, $"{s.Count},{Csv(s.Mean)},{Csv(s.Deviation)},{Csv(s.Low)},{Csv(s.High)},{Csv(s.Min)},{Csv(s.Max)}\n");
            }
        }

        return csv.ToString();
    }

    public static IEnumerable<RunRecord> ValidRepeats(IEnumerable<RunRecord> records) => records.Where(r => r.Repeat > 0 && r.Invalid is null);

    /// <summary>What is missing from the folder. Empty when it can be handed over as complete.</summary>
    public IReadOnlyList<string> FindProblems()
    {
        var problems = new List<string>();
        problems.AddRange(FinalFiles.Where(f => !File.Exists(System.IO.Path.Combine(Path, f))).Select(f => $"{f} is missing"));
        problems.AddRange(Folders.Where(f => !Directory.Exists(System.IO.Path.Combine(Path, f))).Select(f => $"{f}/ is missing"));
        problems.AddRange(ValidRepeats(_records).SelectMany(r => new[] { $"histograms/{r.Name}.csv", $"counters/{r.Name}.csv" })
            .Where(f => !File.Exists(System.IO.Path.Combine(Path, f))).Select(f => $"{f} is missing"));
        if (Info.FinishedUtc is null)
        {
            problems.Add("the run was not finished");
        }

        if (!ValidRepeats(_records).Any())
        {
            problems.Add("there are no valid measurements");
        }

        return problems;
    }

    /// <summary>Packs the folder into one file and reads it back, which also checks every checksum.</summary>
    public static void Pack(string folder, string archive)
    {
        File.Delete(archive);
        ZipFile.CreateFromDirectory(folder, archive, CompressionLevel.Optimal, includeBaseDirectory: false);
        using ZipArchive zip = ZipFile.OpenRead(archive);
        var packed = new Dictionary<string, long>(StringComparer.Ordinal);
        byte[] buffer = new byte[64 * 1024];
        foreach (ZipArchiveEntry entry in zip.Entries.Where(e => !e.FullName.EndsWith('/')))
        {
            using Stream stream = entry.Open();
            long length = 0;
            while (stream.Read(buffer) is > 0 and int read)
            {
                length += read;
            }

            packed[entry.FullName] = length;
        }

        foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            string name = System.IO.Path.GetRelativePath(folder, file).Replace('\\', '/');
            if (!packed.TryGetValue(name, out long length) || length != new FileInfo(file).Length)
            {
                throw new InvalidDataException($"{archive} does not contain {name} correctly");
            }
        }
    }

    private static string Csv(double value) => double.IsFinite(value) ? value.ToString("0.######", CultureInfo.InvariantCulture) : "";
}
