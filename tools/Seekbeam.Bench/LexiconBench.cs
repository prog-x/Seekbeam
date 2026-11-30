using System.Diagnostics;
using System.Text;
using Seekbeam.Core.Catalog;
using Seekbeam.Core.Content;
using Seekbeam.Core.Storage;

namespace Seekbeam.Bench;

/// <summary>
/// Word list of the content index (TD-22): cost of listing the words while indexing (same documents indexed with and
/// without it), size on disk, time to find the words containing a piece, and time of the one-time fill of an index
/// built before the word list existed. Synthetic documents mix words of a vocabulary with numbers and identifiers
/// glued to letters (<c>ITD202507030934</c>), so that most distinct words are identifiers, as on a real disk.
/// </summary>
internal static class LexiconBench
{
    private const int WordsPerDoc = 300;

    public static void Run(string dataDir, int docs, int seed)
    {
        if (Directory.Exists(dataDir)) Directory.Delete(dataDir, true);
        string with = Path.Combine(dataDir, "with"), without = Path.Combine(dataDir, "without");
        var samples = new List<string>();

        double msWith = Index(with, docs, seed, listWords: true, samples);
        double msWithout = Index(without, docs, seed, listWords: false, null);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        long sizeWith = FileSize(with), sizeWithout = FileSize(without);
        Console.WriteLine($"documents: {docs:N0} x {WordsPerDoc} words");
        Console.WriteLine($"indexing: {msWith / docs:F2} ms/doc with the word list, {msWithout / docs:F2} ms/doc without (+{100 * (msWith - msWithout) / msWithout:F0} %)");
        Console.WriteLine($"content.db: {sizeWith / 1048576.0:F1} MB with, {sizeWithout / 1048576.0:F1} MB without (+{(sizeWith - sizeWithout) / 1048576.0:F1} MB, +{100.0 * (sizeWith - sizeWithout) / sizeWithout:F0} %)");

        // One-time fill of an index that has no word list (as after upgrading from 1.1).
        var storage = new SeekbeamStorage(without);
        using (var con = storage.OpenDatabase(ContentDb.FileName))
            CatalogDb.Exec(con, "INSERT OR REPLACE INTO meta(key, value) VALUES('lexicon_backfill', 'pending');");
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        using (var db = new ContentDb(storage))
        {
            var sw = Stopwatch.StartNew();
            db.BackfillLexicon();
            Console.WriteLine($"one-time fill of an index without word list: {sw.Elapsed.TotalSeconds:F1} s ({db.LexiconCount():N0} words)");
        }

        using var db2 = new ContentDb(new SeekbeamStorage(with));
        Console.WriteLine($"distinct words listed: {db2.LexiconCount():N0}");
        var rnd = new Random(seed + 1);
        foreach (int len in new[] { 3, 4, 6, 9, 12 })
        {
            var pieces = new List<string>();
            foreach (var w in samples)
                if (w.Length >= len + 2 && pieces.Count < 200 && rnd.Next(4) == 0) pieces.Add(w.Substring(1 + rnd.Next(w.Length - len - 1), len));
            Measure(db2, $"piece of {len,2} chars", pieces);
        }
        Measure(db2, "absent piece (8 chars)", Enumerable.Range(0, 200).Select(_ => "zq" + rnd.Next(100_000, 999_999)).ToList());
    }

    private static double Index(string dir, int docs, int seed, bool listWords, List<string>? samples)
    {
        var rnd = new Random(seed);
        string[] vocab = Enumerable.Range(0, 30_000).Select(_ => Word(rnd, 4, 11)).ToArray();
        var sw = new Stopwatch();
        using var db = new ContentDb(new SeekbeamStorage(dir)) { StoreText = false, ListWords = listWords };
        var sb = new StringBuilder(WordsPerDoc * 10);
        for (int i = 1; i <= docs; i++)
        {
            sb.Clear();
            for (int w = 0; w < WordsPerDoc; w++)
            {
                int k = rnd.Next(100);
                string word = k < 80 ? vocab[(int)(rnd.NextDouble() * rnd.NextDouble() * vocab.Length)]
                    : k < 90 ? rnd.Next(1000, 99_999_999).ToString()
                    : Word(rnd, 2, 4).ToUpperInvariant() + rnd.NextInt64(100_000_000_000, 999_999_999_999);
                if (rnd.Next(500) == 0 && samples is { Count: < 5000 }) samples.Add(word.ToLowerInvariant());
                sb.Append(word).Append(' ');
            }
            string t = sb.ToString();
            if (listWords) { s_tok.Start(); ContentDb.LexiconWords(t); s_tok.Stop(); }
            sw.Start();
            db.Upsert(i, 0, t.Length, "bench", 1, ContentStatus.Indexed, t, null);
            sw.Stop();
            if (i % 5000 == 0) Console.WriteLine($"  [{(listWords ? "with" : "without")}] {i:N0} docs, {sw.Elapsed.TotalSeconds:F0} s");
        }
        sw.Start();
        db.Optimize();
        sw.Stop();
        if (listWords) Console.WriteLine($"  tokenizing alone: {s_tok.Elapsed.TotalMilliseconds / docs:F2} ms/doc");
        return sw.Elapsed.TotalMilliseconds;
    }

    private static readonly Stopwatch s_tok = new();

    /// <summary>
    /// Upgrade of an existing content index (pass a copy of its data folder): migration to v2, one-time fill of the
    /// word list, size before and after, then pieces taken from the listed words.
    /// </summary>
    public static void RunFill(string dataDir)
    {
        long before = FileSize(dataDir);
        var storage = new SeekbeamStorage(dataDir);
        using (var db = new ContentDb(storage))
        {
            var sw = Stopwatch.StartNew();
            db.BackfillLexicon();
            sw.Stop();
            var (docs, _, chars) = db.Counts();
            Console.WriteLine($"documents: {docs:N0}, text: {chars / 1e6:F0} M characters, words listed: {db.LexiconCount():N0}, fill: {sw.Elapsed.TotalSeconds:F1} s");
            db.Optimize();
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        long after = FileSize(dataDir);
        Console.WriteLine($"content.db: {before / 1048576.0:F1} MB before, {after / 1048576.0:F1} MB after (+{(after - before) / 1048576.0:F1} MB, +{100.0 * (after - before) / before:F0} %)");
        using var db2 = new ContentDb(storage);
        var rnd = new Random(7);
        var words = new List<string>();
        using (var con = storage.OpenDatabase(ContentDb.FileName, readOnly: true))
        using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = "SELECT term FROM lexicon WHERE length(term) >= 8 ORDER BY random() LIMIT 400";
            using var r = cmd.ExecuteReader();
            while (r.Read()) words.Add(r.GetString(0));
        }
        foreach (int len in new[] { 3, 4, 6 })
            Measure(db2, $"piece of {len,2} chars", words.Select(w => w.Substring(1 + rnd.Next(w.Length - len - 1), len)).Take(200).ToList());
    }

    private static void Measure(ContentDb db, string label, List<string> pieces)
    {
        foreach (var p in pieces.Take(10)) db.WordsContaining(p, DeepSearch.MaxWordsPerPiece); // warm-up
        var times = new List<double>();
        long found = 0;
        foreach (var p in pieces)
        {
            var sw = Stopwatch.StartNew();
            found += db.WordsContaining(p, DeepSearch.MaxWordsPerPiece).Count;
            times.Add(sw.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        double P(double q) => times[(int)Math.Min(times.Count - 1, q * times.Count)];
        Console.WriteLine($"{label,-24} n={pieces.Count,3}  p50 {P(0.5):F2} ms  p95 {P(0.95):F2} ms  max {times[^1]:F2} ms  words/piece {found / (double)Math.Max(1, pieces.Count):F1}");
    }

    private static string Word(Random r, int min, int max)
    {
        const string letters = "abcdefghijklmnopqrstuvwxyzeeaaiioouu";
        var sb = new StringBuilder();
        int n = r.Next(min, max + 1);
        for (int i = 0; i < n; i++) sb.Append(letters[r.Next(letters.Length)]);
        return sb.ToString();
    }

    private static long FileSize(string dir) =>
        Directory.GetFiles(Path.Combine(dir, "db"), ContentDb.FileName + "*").Sum(f => new FileInfo(f).Length);
}
