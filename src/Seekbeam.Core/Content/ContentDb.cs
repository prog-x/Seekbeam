using System.IO.Compression;
using System.Text;
using Seekbeam.Core.Catalog;
using Seekbeam.Core.Diagnostics;
using Seekbeam.Core.Storage;
using Microsoft.Data.Sqlite;

namespace Seekbeam.Core.Content;

public enum ContentStatus { Indexed = 0, Empty = 1, Failed = 2, Skipped = 3, Encrypted = 4, TooLarge = 5 }

public sealed record ContentDocInfo(long EntryId, long MTime, long Size, string Extractor, int Version, ContentStatus Status, int Chars, string? Error);

public sealed record ContentHit(long EntryId, double Rank);

/// <summary>
/// content.db: FTS5 contentless index (unicode61, diacritics removed) + compressed extracted text for snippets/preview.
/// Independent lifecycle from the catalog (can be deleted and rebuilt alone).
/// <para>
/// The <c>lexicon</c> table lists the distinct words of the indexed texts, with a trigram index (<c>lexicon_tri</c>) so
/// that a piece of a word (<c>202507030934</c> in <c>IDT202507030934</c>) can be expanded into the whole words that
/// contain it (<see cref="WordsContaining"/>). Only the word list is trigram-indexed, never the texts (TD-22).
/// </para>
/// </summary>
public sealed class ContentDb : IDisposable
{
    public const string FileName = "content.db";
    private readonly SeekbeamStorage _storage;
    private readonly SqliteConnection _w;
    private readonly object _lock = new();
    private readonly System.Collections.Concurrent.ConcurrentBag<SqliteConnection> _readers = new();
    public bool StoreText { get; set; } = true;
    /// <summary>Adds each document's words to the word list (always on in the app; off only to measure its cost).</summary>
    public bool ListWords { get; set; } = true;

    public ContentDb(SeekbeamStorage storage)
    {
        _storage = storage;
        _w = storage.OpenDatabase(FileName);
        CatalogDb.Exec(_w, "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY; PRAGMA cache_size=-4000; PRAGMA busy_timeout=10000;");
        long v = CatalogDb.Scalar<long>(_w, "PRAGMA user_version;");
        if (v == 0)
        {
            CatalogDb.Exec(_w, """
                CREATE VIRTUAL TABLE IF NOT EXISTS content_fts USING fts5(body, content='', contentless_delete=1, tokenize='unicode61 remove_diacritics 2');
                CREATE TABLE IF NOT EXISTS docs(entry_id INTEGER PRIMARY KEY, mtime INTEGER NOT NULL, size INTEGER NOT NULL, extractor TEXT NOT NULL,
                  version INTEGER NOT NULL, status INTEGER NOT NULL, chars INTEGER NOT NULL, error TEXT, indexed_at INTEGER NOT NULL, text BLOB);
                PRAGMA user_version=1;
                """);
            v = 1;
        }
        if (v == 1)
        {
            // v2: word list + trigram index. Filled from the existing index by BackfillLexicon (background task after startup), not here:
            // reading the whole FTS vocabulary can take a while on a large index.
            CatalogDb.Exec(_w, """
                CREATE TABLE IF NOT EXISTS lexicon(id INTEGER PRIMARY KEY, term TEXT NOT NULL UNIQUE);
                CREATE VIRTUAL TABLE IF NOT EXISTS lexicon_tri USING fts5(term, content='lexicon', content_rowid='id', tokenize='trigram', detail='none');
                CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT) WITHOUT ROWID;
                INSERT OR REPLACE INTO meta(key, value) SELECT 'lexicon_backfill', 'v1' WHERE EXISTS(SELECT 1 FROM docs);
                PRAGMA user_version=2;
                """);
        }
        _backfillNeeded = CatalogDb.Scalar<long>(_w, "SELECT COUNT(*) FROM meta WHERE key='lexicon_backfill'") > 0;
    }

    /// <summary>
    /// New words are listed in batches (<see cref="FlushWordList"/>): inserting them document by document made content
    /// indexing several times slower (random inserts into the unique index and the trigram index on every commit).
    /// Until their batch is written they wait in <see cref="_pendingWords"/>, where searches look too. A batch not
    /// written before a crash is not lost: the <c>lexicon_backfill</c> marker, set as soon as words wait, makes
    /// Seekbeam list the whole vocabulary of the full-text index again at the next startup (<see cref="BackfillLexicon"/>).
    /// </summary>
    public const int WordBatch = 20_000;
    private readonly HashSet<string> _pendingWords = new(StringComparer.Ordinal);
    private readonly object _pendingLock = new();
    /// <summary>Words known to be listed, so that the common words of every document cost nothing (bounded, ~3 MB).</summary>
    private readonly HashSet<string> _recentWords = new(StringComparer.Ordinal);
    private const int RecentWordsMax = 50_000;
    private bool _markerWritten;
    private volatile bool _backfillNeeded;

    /// <summary>Words shorter than this are not listed: a piece of 3+ characters strictly inside them is impossible.</summary>
    public const int LexiconMinLength = 4;
    /// <summary>Longer "words" are mostly encoded data (base64, hashes): not listed.</summary>
    public const int LexiconMaxLength = 64;

    /// <summary>
    /// True when the word list must be filled from the full-text index: an index built before the word list existed
    /// (content.db v1), or a batch of words lost in a crash.
    /// </summary>
    public bool LexiconBackfillPending => _backfillNeeded;

    /// <summary>
    /// Fills the word list from the full-text index (one pass over its vocabulary, about 2 s per million words).
    /// Runs on a background task a few seconds after startup (retried by maintenance), only when <see cref="LexiconBackfillPending"/>.
    /// </summary>
    public void BackfillLexicon()
    {
        if (!_backfillNeeded) return;
        lock (_lock)
        {
            if (!_backfillNeeded) return; // filled by a concurrent call meanwhile
            FlushWordListLocked();
            CatalogDb.Exec(_w, $"""
                CREATE VIRTUAL TABLE IF NOT EXISTS temp.content_vocab USING fts5vocab(main, content_fts, row);
                BEGIN;
                INSERT OR IGNORE INTO lexicon(term) SELECT term FROM temp.content_vocab WHERE length(term) BETWEEN {LexiconMinLength} AND {LexiconMaxLength};
                INSERT INTO lexicon_tri(lexicon_tri) VALUES('rebuild');
                DELETE FROM meta WHERE key='lexicon_backfill';
                COMMIT;
                DROP TABLE temp.content_vocab;
                """);
            _backfillNeeded = false;
            _markerWritten = false;
        }
    }

    /// <summary>Writes the waiting words to the word list and its trigram index (one transaction, sorted inserts).</summary>
    public void FlushWordList()
    {
        lock (_lock) FlushWordListLocked();
    }

    private void FlushWordListLocked()
    {
        string[] batch;
        lock (_pendingLock) batch = [.. _pendingWords];
        if (batch.Length == 0)
        {
            if (_markerWritten && !_backfillNeeded) { CatalogDb.Exec(_w, "DELETE FROM meta WHERE key='lexicon_backfill'"); _markerWritten = false; }
            return;
        }
        Array.Sort(batch, StringComparer.Ordinal); // neighbouring keys: far fewer B-tree pages touched
        using (var tx = _w.BeginTransaction())
        {
            long before = CatalogDb.Scalar<long>(_w, "SELECT IFNULL(MAX(id), 0) FROM lexicon");
            using (var ins = _w.CreateCommand())
            {
                ins.Transaction = tx;
                ins.CommandText = "INSERT OR IGNORE INTO lexicon(term) VALUES($t)";
                var pt = ins.Parameters.Add("$t", SqliteType.Text);
                foreach (var w in batch) { pt.Value = w; ins.ExecuteNonQuery(); }
            }
            using (var tri = _w.CreateCommand())
            {
                tri.Transaction = tx;
                tri.CommandText = "INSERT INTO lexicon_tri(rowid, term) SELECT id, term FROM lexicon WHERE id > $before"
                                  + (_backfillNeeded ? "" : "; DELETE FROM meta WHERE key='lexicon_backfill'");
                tri.Parameters.AddWithValue("$before", before);
                tri.ExecuteNonQuery();
            }
            tx.Commit();
        }
        if (!_backfillNeeded) _markerWritten = false;
        lock (_pendingLock) foreach (var w in batch) _pendingWords.Remove(w);
        if (_recentWords.Count + batch.Length > RecentWordsMax) _recentWords.Clear();
        foreach (var w in batch.Length > RecentWordsMax ? batch[..RecentWordsMax] : batch) _recentWords.Add(w);
    }

    /// <summary>
    /// The distinct words of a text, as the full-text index sees them (letters and digits, lower case, without
    /// diacritics), limited to the lengths kept in the word list.
    /// </summary>
    public static HashSet<string> LexiconWords(string text)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        var sb = new StringBuilder(LexiconMaxLength + 8);
        bool tooLong = false;
        foreach (char ch in text)
        {
            if (!char.IsLetterOrDigit(ch))
            {
                if (!tooLong && sb.Length >= LexiconMinLength) words.Add(sb.ToString());
                sb.Clear(); tooLong = false;
                continue;
            }
            if (tooLong) continue;
            AppendFolded(sb, ch);
            if (sb.Length > LexiconMaxLength) tooLong = true;
        }
        if (!tooLong && sb.Length >= LexiconMinLength) words.Add(sb.ToString());
        return words;
    }

    /// <summary>Lower case without diacritics (the folding of the unicode61 tokenizer with remove_diacritics).</summary>
    public static string FoldWord(string word)
    {
        var sb = new StringBuilder(word.Length);
        foreach (char ch in word) AppendFolded(sb, ch);
        return sb.ToString();
    }

    private static void AppendFolded(StringBuilder sb, char ch)
    {
        if (ch < 128) { sb.Append(char.ToLowerInvariant(ch)); return; }
        foreach (char c in ch.ToString().Normalize(NormalizationForm.FormD))
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark)
                sb.Append(char.ToLowerInvariant(c));
    }

    /// <summary>
    /// Whole words of the indexed texts that contain <paramref name="piece"/> (3+ letters or digits) but do not start
    /// with it (the prefix query already finds those), shortest first: <c>202507030934</c> gives <c>idt202507030934</c>. At most <paramref name="max"/> words, chosen among the
    /// first <paramref name="scan"/> candidates of the trigram index (bounded cost for very common pieces).
    /// </summary>
    public List<string> WordsContaining(string piece, int max = 64, int scan = 2000)
    {
        string p = FoldWord(piece);
        var res = new List<string>();
        if (p.Length < 3 || !p.All(char.IsLetterOrDigit)) return res;
        var found = new HashSet<string>(StringComparer.Ordinal);
        var con = RentReader();
        try
        {
            // 1) The trigram index answers LIKE '%piece%' (detail=none rejects trigram phrases in MATCH). The piece holds
            //    only letters and digits, so it has no LIKE wildcard to escape.
            using (var cmd = con.CreateCommand())
            {
                cmd.CommandText = "SELECT term FROM lexicon_tri WHERE term LIKE $q LIMIT $scan";
                cmd.Parameters.AddWithValue("$q", "%" + p + "%");
                cmd.Parameters.AddWithValue("$scan", scan);
                using var r = cmd.ExecuteReader();
                while (r.Read()) found.Add(r.GetString(0));
            }
        }
        catch (SqliteException ex) { Log.Debug("Content", "Lexicon query rejected: " + ex.Message); }
        finally { ReturnReader(con); }
        // 2) Words waiting for their batch (at most WordBatch, in memory).
        lock (_pendingLock)
            foreach (var w in _pendingWords)
                if (w.Contains(p, StringComparison.Ordinal)) found.Add(w);
        // Words starting with the piece are left out: the prefix query already finds them.
        res.AddRange(found.Where(t => !t.StartsWith(p, StringComparison.Ordinal))
                          .OrderBy(t => t.Length).ThenBy(t => t, StringComparer.Ordinal).Take(max));
        return res;
    }

    /// <summary>Number of distinct words listed (dashboard, benchmarks).</summary>
    public long LexiconCount()
    {
        lock (_lock) return CatalogDb.Scalar<long>(_w, "SELECT COUNT(*) FROM lexicon");
    }

    public SqliteConnection RentReader()
    {
        if (_readers.TryTake(out var c)) return c;
        var con = _storage.OpenDatabase(FileName, readOnly: true);
        CatalogDb.Exec(con, "PRAGMA query_only=1; PRAGMA cache_size=-2000; PRAGMA busy_timeout=5000;");
        return con;
    }

    public void ReturnReader(SqliteConnection c) { if (_readers.Count < 4) _readers.Add(c); else c.Dispose(); }

    public ContentDocInfo? GetInfo(long entryId)
    {
        var con = RentReader();
        try
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText = "SELECT entry_id, mtime, size, extractor, version, status, chars, error FROM docs WHERE entry_id=$id";
            cmd.Parameters.AddWithValue("$id", entryId);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            return new ContentDocInfo(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetString(3), r.GetInt32(4), (ContentStatus)r.GetInt32(5), r.GetInt32(6), r.IsDBNull(7) ? null : r.GetString(7));
        }
        finally { ReturnReader(con); }
    }

    /// <summary>Replaces the document for an entry (short transaction).</summary>
    public void Upsert(long entryId, long mtime, long size, string extractor, int version, ContentStatus status, string text, string? error)
    {
        byte[]? blob = StoreText && text.Length > 0 ? Compress(text) : null;
        var words = ListWords && text.Length > 0 ? LexiconWords(text) : null; // outside the lock: tokenizing a long text takes time
        lock (_lock)
        {
            using var tx = _w.BeginTransaction();
            using (var del = _w.CreateCommand())
            {
                del.Transaction = tx;
                del.CommandText = "DELETE FROM content_fts WHERE rowid=$id";
                del.Parameters.AddWithValue("$id", entryId);
                del.ExecuteNonQuery();
            }
            if (text.Length > 0)
            {
                using var ins = _w.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = "INSERT INTO content_fts(rowid, body) VALUES($id, $b)";
                ins.Parameters.AddWithValue("$id", entryId);
                ins.Parameters.AddWithValue("$b", text);
                ins.ExecuteNonQuery();
            }
            // Words not known to be listed yet wait for the next batch; the marker records that some may be lost on a crash.
            List<string>? fresh = words?.Where(w => !_recentWords.Contains(w)).ToList();
            if (fresh is { Count: > 0 } && !_markerWritten)
            {
                using var mark = _w.CreateCommand();
                mark.Transaction = tx;
                mark.CommandText = "INSERT OR REPLACE INTO meta(key, value) VALUES('lexicon_backfill', 'words')";
                mark.ExecuteNonQuery();
            }
            using (var up = _w.CreateCommand())
            {
                up.Transaction = tx;
                up.CommandText = "INSERT OR REPLACE INTO docs(entry_id,mtime,size,extractor,version,status,chars,error,indexed_at,text) VALUES($id,$m,$s,$x,$v,$st,$c,$e,$t,$txt)";
                up.Parameters.AddWithValue("$id", entryId);
                up.Parameters.AddWithValue("$m", mtime);
                up.Parameters.AddWithValue("$s", size);
                up.Parameters.AddWithValue("$x", extractor);
                up.Parameters.AddWithValue("$v", version);
                up.Parameters.AddWithValue("$st", (int)status);
                up.Parameters.AddWithValue("$c", text.Length);
                up.Parameters.AddWithValue("$e", (object?)error ?? DBNull.Value);
                up.Parameters.AddWithValue("$t", DateTime.UtcNow.Ticks);
                up.Parameters.AddWithValue("$txt", (object?)blob ?? DBNull.Value);
                up.ExecuteNonQuery();
            }
            tx.Commit();
            if (fresh is { Count: > 0 })
            {
                _markerWritten = true;
                int waiting;
                lock (_pendingLock) { foreach (var w in fresh) _pendingWords.Add(w); waiting = _pendingWords.Count; }
                if (waiting >= WordBatch) FlushWordListLocked();
            }
        }
    }

    public void Delete(long entryId)
    {
        lock (_lock)
        {
            using var tx = _w.BeginTransaction();
            using var cmd = _w.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM content_fts WHERE rowid=$id; DELETE FROM docs WHERE entry_id=$id;";
            cmd.Parameters.AddWithValue("$id", entryId);
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
    }

    public void DeleteAll()
    {
        lock (_lock)
        {
            CatalogDb.Exec(_w, """
            DELETE FROM content_fts; DELETE FROM docs; INSERT INTO content_fts(content_fts) VALUES('optimize');
            INSERT INTO lexicon_tri(lexicon_tri) VALUES('delete-all'); DELETE FROM lexicon; DELETE FROM meta WHERE key='lexicon_backfill';
            """);
            lock (_pendingLock) _pendingWords.Clear();
            _recentWords.Clear();
            _markerWritten = false;
            _backfillNeeded = false;
        }
    }

    /// <summary>Full-text search (FTS5 MATCH expression), best BM25 first.</summary>
    public List<ContentHit> Search(string ftsExpression, int limit)
    {
        var res = new List<ContentHit>();
        var con = RentReader();
        try
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText = "SELECT rowid, bm25(content_fts) FROM content_fts WHERE content_fts MATCH $q ORDER BY bm25(content_fts) LIMIT $n";
            cmd.Parameters.AddWithValue("$q", ftsExpression);
            cmd.Parameters.AddWithValue("$n", limit);
            using var r = cmd.ExecuteReader();
            while (r.Read()) res.Add(new ContentHit(r.GetInt64(0), r.GetDouble(1)));
        }
        catch (SqliteException ex) { Log.Debug("Content", "FTS query rejected: " + ex.Message); }
        finally { ReturnReader(con); }
        return res;
    }

    public string? GetText(long entryId)
    {
        var con = RentReader();
        try
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText = "SELECT text FROM docs WHERE entry_id=$id";
            cmd.Parameters.AddWithValue("$id", entryId);
            return cmd.ExecuteScalar() is byte[] b ? Decompress(b) : null;
        }
        finally { ReturnReader(con); }
    }

    public (long Docs, long Failed, long Chars) Counts()
    {
        var con = RentReader();
        try
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*), IFNULL(SUM(status=2),0), IFNULL(SUM(chars),0) FROM docs";
            using var r = cmd.ExecuteReader();
            r.Read();
            return (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2));
        }
        finally { ReturnReader(con); }
    }

    /// <summary>Removes documents whose catalog entry no longer exists (maintenance, batched).</summary>
    public int DeleteOrphans(Func<long, bool> entryExists, int max = 5000)
    {
        var ids = new List<long>();
        var con = RentReader();
        try
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText = "SELECT entry_id FROM docs";
            using var r = cmd.ExecuteReader();
            while (r.Read() && ids.Count < max) { long id = r.GetInt64(0); if (!entryExists(id)) ids.Add(id); }
        }
        finally { ReturnReader(con); }
        foreach (var id in ids) Delete(id);
        return ids.Count;
    }

    public void Optimize()
    {
        lock (_lock)
        {
            FlushWordListLocked();
            CatalogDb.Exec(_w, "INSERT INTO content_fts(content_fts) VALUES('optimize'); INSERT INTO lexicon_tri(lexicon_tri) VALUES('optimize'); PRAGMA optimize; PRAGMA wal_checkpoint(TRUNCATE);");
        }
    }

    public long FileSizeBytes() => _storage.FileSize(Path.Combine("db", FileName)) + _storage.FileSize(Path.Combine("db", FileName + "-wal"));

    private static byte[] Compress(string text)
    {
        var ms = new MemoryStream();
        using (var z = new DeflateStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            z.Write(bytes);
        }
        return ms.ToArray();
    }

    private static string Decompress(byte[] blob)
    {
        using var z = new DeflateStream(new MemoryStream(blob), CompressionMode.Decompress);
        using var sr = new StreamReader(z, Encoding.UTF8);
        return sr.ReadToEnd();
    }

    public void Dispose()
    {
        try { lock (_lock) { FlushWordListLocked(); CatalogDb.Exec(_w, "PRAGMA optimize; PRAGMA wal_checkpoint(TRUNCATE);"); } } catch (SqliteException) { }
        while (_readers.TryTake(out var r)) r.Dispose();
        _w.Dispose();
    }
}
