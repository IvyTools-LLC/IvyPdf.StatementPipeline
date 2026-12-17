using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using IvyPdf;
using IvyPdf.Layout;
using StatementPipeline.Rules;

namespace StatementPipeline;

/// <summary>
/// A small, complete pipeline around the extraction rules in Rules/ (balance-sheet and cash-flow fields of a 10-Q or 10-K):
///
///   convert  &lt;pdf file or folder&gt; &lt;ipb folder&gt; [--force]             PDF -> .ipb (tokens + layout), once per document
///   extract  &lt;ipb folder&gt; &lt;results folder&gt; [--shard i/n] [--doc NAME] [--trace] [--force]
///                                                                     run every rule; one JSON file per document, with evidence
///   report   &lt;results folder&gt;                                           values, "not reported" and errors per field, and the reasons
///   score    &lt;results folder&gt; &lt;expected.json&gt;                         right / wrong / missed / extra per field against known answers
///   show     &lt;ipb file&gt; &lt;field name&gt; &lt;out.png&gt;                         the page with the field's cell marked - what a review screen shows
///
/// Shape worth copying: conversion is the only slow step and happens once; extraction reads .ipb in milliseconds, so rules can be rerun
/// freely; every result is written next to the versions that produced it, atomically, and a rerun skips what is already done (same
/// document, same rules version, same library); work is split across processes with --shard, not threads.
/// </summary>
internal static class Program
{
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    private static int Main(string[] args)
    {
        if (args.Length < 2) { Console.Error.WriteLine("usage: convert|extract|report|show ... (see the comment at the top of Program.cs)"); return 2; }
        IvyPdf.License.SetStatus(IvyPdf.LicenseStatus.Community);
        return args[0] switch
        {
            "convert" => ConvertDocuments(args),
            "extract" => ExtractAll(args),
            "report" => Report(args[1]),
            "score" => Score(args),
            "show" => Show(args),
            _ => Fail("unknown verb " + args[0]),
        };
    }

    // ---- convert -----------------------------------------------------------------------------------------------------------

    private static int ConvertDocuments(string[] args)
    {
        string source = args[1], outDir = args.Length > 2 ? args[2] : throw new ArgumentException("convert <pdf file or folder> <ipb folder>");
        bool force = args.Contains("--force");
        Directory.CreateDirectory(outDir);
        var pdfs = File.Exists(source) ? new[] { source } : Directory.GetFiles(source, "*.pdf", SearchOption.AllDirectories).OrderBy(x => x).ToArray();
        foreach (var pdf in pdfs)
        {
            string name = Path.GetFileNameWithoutExtension(pdf), target = Path.Combine(outDir, name + ".ipb");
            if (File.Exists(target) && !force) { Console.WriteLine("skip    " + name); continue; }
            try
            {
                var p = PdfLayout.Open(pdf);          // reads with the options the layout expects
                p.BuildLayout();                      // the models run here; measure throughput on your corpus
                string temp = target + ".tmp";
                p.SaveIpb(temp);                      // tokens + layout
                File.Move(temp, target, overwrite: true);   // a half-written file is never a result
                Console.WriteLine($"convert {name}  ({p.Layout().Pages.Count} pages; {p.Layout().BuiltWith})");
            }
            catch (Exception ex) { Console.Error.WriteLine($"FAILED  {name}: {ex.GetType().Name}: {ex.Message.Split('\n')[0]}"); }
        }
        return 0;
    }

    // ---- extract -----------------------------------------------------------------------------------------------------------

    private static int ExtractAll(string[] args)
    {
        string ipbDir = args[1], outDir = args.Length > 2 ? args[2] : throw new ArgumentException("extract <ipb folder> <results folder>");
        bool trace = args.Contains("--trace"), force = args.Contains("--force");
        string? only = Arg(args, "--doc"), onlyField = Arg(args, "--field");
        var (shard, shards) = ParseShard(Arg(args, "--shard"));
        Directory.CreateDirectory(outDir);
        var fields = typeof(StatementFields).GetMethods(BindingFlags.Public | BindingFlags.Static).Where(m => m.ReturnType == typeof(Field) && (onlyField == null || m.Name == onlyField)).ToList();
        string library = typeof(PdfLayout).Assembly.GetName().Version?.ToString() ?? "?";

        var files = Directory.GetFiles(ipbDir, "*.ipb").OrderBy(x => x).Where((f, i) => i % shards == shard - 1)
            .Where(f => only == null || Path.GetFileNameWithoutExtension(f) == only).ToList();
        foreach (var ipb in files)
        {
            string doc = Path.GetFileNameWithoutExtension(ipb), target = Path.Combine(outDir, doc + ".json");
            if (!force && AlreadyDone(target, StatementFields.Version, library)) { Console.WriteLine("skip    " + doc); continue; }
            try
            {
                var p = PdfLayout.OpenIpb(ipb);
                var record = new JsonObject
                {
                    ["document"] = doc,
                    ["ipbSha256"] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(ipb))),
                    ["library"] = library,
                    ["rules"] = StatementFields.Version,
                    ["builtWith"] = p.Layout().BuiltWith,
                };
                var results = new JsonObject();
                foreach (var f in fields)
                {
                    p.ParsingHistory.Clear();
                    try
                    {
                        var got = (Field)f.Invoke(null, new object[] { p })!;
                        results[f.Name] = got.Value != null
                            ? new JsonObject
                            {
                                ["status"] = "value", ["value"] = got.Value, ["page"] = got.Page, ["source"] = got.Source,
                                ["evidence"] = got.Evidence == null ? null : JsonNode.Parse(got.Evidence.ToJson()),
                                ["trace"] = trace ? Trace(p) : null,
                            }
                            : new JsonObject { ["status"] = "not reported", ["reason"] = got.Source, ["trace"] = trace ? Trace(p) : null };
                    }
                    catch (TargetInvocationException e)
                    {
                        // a step that fails says which and why (ParserException carries the step history); keep it - it is what a person needs to fix the rule
                        results[f.Name] = new JsonObject
                        {
                            ["status"] = "error", ["reason"] = e.InnerException!.GetType().Name + ": " + e.InnerException.Message.Split('\n')[0],
                            ["trace"] = Trace(p),
                        };
                    }
                }
                record["fields"] = results;
                string temp = target + ".tmp";
                File.WriteAllText(temp, record.ToJsonString(Pretty));
                File.Move(temp, target, overwrite: true);
                Console.WriteLine($"extract {doc}: {results.Count(kv => kv.Value!["status"]!.GetValue<string>() == "value")} of {results.Count} fields have a value");
            }
            catch (Exception ex) { Console.Error.WriteLine($"FAILED  {doc}: {ex.GetType().Name}: {ex.Message.Split('\n')[0]}"); }
        }
        return 0;
    }

    private static JsonArray Trace(PdfParser p) => new(p.ParsingHistory.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());

    private static bool AlreadyDone(string target, string rules, string library)
    {
        if (!File.Exists(target)) return false;
        try
        {
            var j = JsonNode.Parse(File.ReadAllText(target))!;
            return j["rules"]?.GetValue<string>() == rules && j["library"]?.GetValue<string>() == library;
        }
        catch { return false; }
    }

    // ---- report ------------------------------------------------------------------------------------------------------------

    private static int Report(string dir)
    {
        var docs = Directory.GetFiles(dir, "*.json").Select(f => JsonNode.Parse(File.ReadAllText(f))!).ToList();
        Console.WriteLine($"{docs.Count} documents");
        var byField = new SortedDictionary<string, int[]>();            // value, not reported, error
        var reasons = new Dictionary<string, int>();
        foreach (var d in docs)
            foreach (var (name, r) in d["fields"]!.AsObject())
            {
                string status = r!["status"]!.GetValue<string>();
                if (!byField.ContainsKey(name)) byField[name] = new int[3];
                byField[name][status == "value" ? 0 : status == "error" ? 2 : 1]++;
                if (status != "value")
                {
                    // the reasons, cut at the first quote so that "no row for 'x'" groups with "no row for 'y'"
                    string reason = r["reason"]?.GetValue<string>() ?? "";
                    int cut = reason.IndexOf('\'');
                    string key = name + ": " + (cut > 0 ? reason[..cut] : reason[..Math.Min(70, reason.Length)]);
                    reasons[key] = reasons.GetValueOrDefault(key) + 1;
                }
            }
        Console.WriteLine($"{"field",-34} value  not reported  error");
        foreach (var (name, c) in byField) Console.WriteLine($"{name,-34} {c[0],5}  {c[1],12}  {c[2],5}");
        Console.WriteLine();
        Console.WriteLine("the most common reasons for no value (the places to improve a rule):");
        foreach (var (reason, n) in reasons.OrderByDescending(kv => kv.Value).Take(10)) Console.WriteLine($"  {n,3}  {reason}");
        return 0;
    }

    // ---- score -------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Against known answers: expected.json is { document: { field: number or null } } (null = the document does not report it). A value is right
    /// when it is within 0.05% (at least 1 unit) of the answer; "missed" is an answer with no value, "extra" a value where the answer is null.
    /// The failing cases are listed with the reason the rule gave - read those, by reason, before changing a rule.
    /// </summary>
    private static int Score(string[] args)
    {
        string dir = args[1], expectedPath = args.Length > 2 ? args[2] : throw new ArgumentException("score <results folder> <expected.json>");
        var expected = JsonNode.Parse(File.ReadAllText(expectedPath))!.AsObject();
        var tally = new SortedDictionary<string, int[]>();            // right, wrong, missed, extra
        var failures = new List<string>();
        foreach (var file in Directory.GetFiles(dir, "*.json").OrderBy(x => x))
        {
            var record = JsonNode.Parse(File.ReadAllText(file))!;
            string doc = record["document"]!.GetValue<string>();
            if (expected[doc] is not JsonObject answers) continue;
            foreach (var (name, r) in record["fields"]!.AsObject())
            {
                if (!answers.ContainsKey(name)) continue;
                decimal? want = answers[name]?.GetValue<decimal>();
                decimal? got = r!["status"]!.GetValue<string>() == "value" ? r["value"]!.GetValue<decimal>() : null;
                if (!tally.ContainsKey(name)) tally[name] = new int[4];
                int slot = want == null ? (got == null ? 0 : 3)
                         : got == null ? 2
                         : Math.Abs(got.Value - want.Value) <= Math.Max(1m, Math.Abs(want.Value) * 0.0005m) ? 0 : 1;
                tally[name][slot]++;
                if (slot != 0) failures.Add($"{(new[] { "right", "WRONG", "missed", "EXTRA" })[slot],-7} {doc,-28} {name,-30} want {want?.ToString() ?? "null"}, got {got?.ToString() ?? "no value"}"
                                            + (got == null ? "  (" + (r["reason"]?.GetValue<string>() ?? "") + ")" : $"  ({r["source"]?.GetValue<string>()})"));
            }
        }
        Console.WriteLine($"{"field",-34} right  wrong  missed  extra");
        foreach (var (name, c) in tally) Console.WriteLine($"{name,-34} {c[0],5}  {c[1],5}  {c[2],6}  {c[3],5}");
        int total = tally.Values.Sum(c => c.Sum()), right = tally.Values.Sum(c => c[0]);
        Console.WriteLine($"{"all",-34} {right,5} of {total} = {(total == 0 ? 0 : 100.0 * right / total):F1}%");
        Console.WriteLine();
        foreach (var f in failures.Take(60)) Console.WriteLine(f);
        if (failures.Count > 60) Console.WriteLine($"... and {failures.Count - 60} more");
        return 0;
    }

    // ---- show --------------------------------------------------------------------------------------------------------------

    private static int Show(string[] args)
    {
        string ipb = args[1], field = args.Length > 2 ? args[2] : throw new ArgumentException("show <ipb file> <field> <out.png>"), png = args.Length > 3 ? args[3] : "evidence.png";
        var p = PdfLayout.OpenIpb(ipb);
        var method = typeof(StatementFields).GetMethod(field) ?? throw new ArgumentException("no such field: " + field);
        var got = (Field)method.Invoke(null, new object[] { p })!;
        if (got.Evidence == null) { Console.WriteLine($"{field}: no value ({got.Source}); nothing to mark"); return 1; }
        File.WriteAllBytes(png, p.GetLocationPng(got.Evidence));
        Console.WriteLine($"{field} = {got.Value}  ({got.Source}, page {got.Page}) -> {png}");
        return 0;
    }

    private static (int shard, int shards) ParseShard(string? text)
    {
        if (text == null) return (1, 1);
        var parts = text.Split('/');
        return (int.Parse(parts[0]), int.Parse(parts[1]));
    }

    private static string? Arg(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static int Fail(string message) { Console.Error.WriteLine(message); return 2; }
}
