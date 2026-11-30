using Seekbeam.Core.Catalog;
using Seekbeam.Core.Content;
using Seekbeam.Core.Storage;

namespace Seekbeam.Core.Tests;

/// <summary>
/// Pieces of longer words in the content index (TD-22): the word list, its trigram index, the query expansion and the
/// one-time fill of an index built before the word list existed.
/// </summary>
public sealed class ContentWithinWordsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "seekbeam-within", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void LexiconWordsFollowTheFullTextTokenizer()
    {
        var w = ContentDb.LexiconWords("Réf. IDT202507030934 ; Élève_Zoé a-b abc " + new string('x', 80) + " Ünïcödé");
        Assert.Contains("idt202507030934", w);
        Assert.Contains("eleve", w);       // '_' separates words, accents removed, lower case
        Assert.Contains("unicode", w);
        Assert.DoesNotContain("abc", w);   // shorter than LexiconMinLength: a 3+ piece cannot be strictly inside
        Assert.DoesNotContain("ref", w);
        Assert.DoesNotContain(w, x => x.StartsWith("xxx"));  // encoded data, not a word
        Assert.Equal("eleve", ContentDb.FoldWord("ÉLÈVE"));
    }

    [Fact]
    public void WordsContainingFindsPiecesInsideLongerWords()
    {
        using var db = new ContentDb(new SeekbeamStorage(_dir));
        db.Upsert(1, 0, 0, "test", 1, ContentStatus.Indexed, "Commande IDT202507030934 du client ; réf. idt202507031200", null);
        db.Upsert(2, 0, 0, "test", 1, ContentStatus.Indexed, "Facture 202507030934 seule et sous-traitance", null);

        Assert.Equal(["idt202507030934"], db.WordsContaining("202507030934"));     // not the word itself (prefix query)
        Assert.Equal(["idt202507030934", "idt202507031200"], db.WordsContaining("2025070"));
        Assert.Equal(["traitance"], db.WordsContaining("RAITA"));                   // case-insensitive
        Assert.Empty(db.WordsContaining("trait"));                                  // only words starting with it
        Assert.Empty(db.WordsContaining("07"));                                     // under 3 characters
        Assert.Empty(db.WordsContaining("idt-2025"));                               // not a single word
        Assert.Empty(db.WordsContaining("zzzz"));
        Assert.Single(db.WordsContaining("2025070", max: 1));

        // Upserting the same document again does not duplicate words; a full reindex empties the list.
        long words = db.LexiconCount();
        db.Upsert(1, 0, 0, "test", 1, ContentStatus.Indexed, "Commande IDT202507030934 du client ; réf. idt202507031200", null);
        Assert.Equal(words, db.LexiconCount());
        db.DeleteAll();
        Assert.Equal(0, db.LexiconCount());
        Assert.Empty(db.WordsContaining("202507030934"));
    }

    [Fact]
    public void SearchExpandsPiecesOnlyWhenStricterStepsFindNothing()
    {
        var storage = new SeekbeamStorage(_dir);
        using var db = new ContentDb(storage);
        db.Upsert(1, 0, 0, "test", 1, ContentStatus.Indexed, "Commande IDT202507030934 du client", null);
        db.Upsert(2, 0, 0, "test", 1, ContentStatus.Indexed, "Le budget 2025 est validé", null);

        var dq = DeepSearch.Parse("202507030934 client", TermMatch.WithinWords, w => db.WordsContaining(w));
        Assert.Equal("(\"202507030934\"* OR \"idt202507030934\") AND \"client\"*", dq.FtsExpression); // "client" has no longer word
        Assert.Equal([1L], db.Search(dq.FtsExpression, 10).Select(h => h.EntryId));
        // Exact and prefix modes never expand.
        Assert.DoesNotContain("idt", DeepSearch.Parse("202507030934", TermMatch.Prefix, w => db.WordsContaining(w)).FtsExpression);
        // A quoted phrase or an explicit prefix keeps its meaning.
        Assert.DoesNotContain("idt", DeepSearch.Parse("\"202507030934\" 2025*", TermMatch.WithinWords, w => db.WordsContaining(w)).FtsExpression);
    }

    [Fact]
    public void IndexBuiltBeforeTheWordListIsFilledOnce()
    {
        var storage = new SeekbeamStorage(_dir);
        // A content.db as created by Seekbeam 1.1 (user_version 1, no word list).
        using (var con = storage.OpenDatabase(ContentDb.FileName))
            CatalogDb.Exec(con, """
                CREATE VIRTUAL TABLE content_fts USING fts5(body, content='', contentless_delete=1, tokenize='unicode61 remove_diacritics 2');
                CREATE TABLE docs(entry_id INTEGER PRIMARY KEY, mtime INTEGER NOT NULL, size INTEGER NOT NULL, extractor TEXT NOT NULL,
                  version INTEGER NOT NULL, status INTEGER NOT NULL, chars INTEGER NOT NULL, error TEXT, indexed_at INTEGER NOT NULL, text BLOB);
                INSERT INTO content_fts(rowid, body) VALUES(7, 'Étapes installation IDT202507030934 Carrosserie');
                INSERT INTO docs VALUES(7, 0, 0, 'xlsx', 1, 0, 40, NULL, 0, NULL);
                PRAGMA user_version=1;
                """);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        using var db = new ContentDb(storage);
        Assert.True(db.LexiconBackfillPending);
        Assert.Empty(db.WordsContaining("202507030934"));
        db.BackfillLexicon();
        Assert.False(db.LexiconBackfillPending);
        Assert.Equal(["idt202507030934"], db.WordsContaining("202507030934"));
        Assert.Equal(["etapes"], db.WordsContaining("tape"));
        db.BackfillLexicon(); // no-op once done
        Assert.Equal(["idt202507030934"], db.WordsContaining("202507030934"));
    }

    [Fact]
    public void WordsAreFoundBeforeAndAfterTheirBatchReachesTheTrigramIndex()
    {
        var storage = new SeekbeamStorage(_dir);
        using (var db = new ContentDb(storage))
        {
            db.Upsert(1, 0, 0, "test", 1, ContentStatus.Indexed, "ITD202507030934 alpha", null);
            Assert.Equal(["itd202507030934"], db.WordsContaining("202507030934")); // not batched yet: scanned
            db.FlushWordList();
            Assert.Equal(["itd202507030934"], db.WordsContaining("202507030934")); // from the trigram index
            db.Upsert(2, 0, 0, "test", 1, ContentStatus.Indexed, "XYZ202507030934 beta", null);
            Assert.Equal(["itd202507030934", "xyz202507030934"], db.WordsContaining("202507030934")); // both paths
            // A batch large enough is flushed by the upsert itself.
            db.Upsert(3, 0, 0, "test", 1, ContentStatus.Indexed,
                string.Join(' ', Enumerable.Range(0, ContentDb.WordBatch + 10).Select(i => "w" + i.ToString("D6"))), null);
            Assert.Contains("w001234", db.WordsContaining("01234"));
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        using (var db = new ContentDb(storage)) // the batch position survives a restart (and Dispose flushed the rest)
        {
            Assert.Equal(["itd202507030934", "xyz202507030934"], db.WordsContaining("202507030934"));
            db.Upsert(4, 0, 0, "test", 1, ContentStatus.Indexed, "ABC202507030934", null);
            Assert.Equal(["abc202507030934", "itd202507030934", "xyz202507030934"], db.WordsContaining("202507030934"));
        }
    }

    [Fact]
    public void WordsWaitingForTheirBatchAreRecoveredAfterACrash()
    {
        var storage = new SeekbeamStorage(_dir);
        var crashed = new ContentDb(storage);
        crashed.Upsert(1, 0, 0, "test", 1, ContentStatus.Indexed, "ITD202507030934", null);
        Assert.Equal(["itd202507030934"], crashed.WordsContaining("202507030934")); // waiting, in memory
        // Another process opens the same files without the first one having flushed (as after a crash).
        using (var db = new ContentDb(storage))
        {
            Assert.True(db.LexiconBackfillPending);
            Assert.Empty(db.WordsContaining("202507030934"));
            db.BackfillLexicon();
            Assert.False(db.LexiconBackfillPending);
            Assert.Equal(["itd202507030934"], db.WordsContaining("202507030934"));
        }
        crashed.Dispose();
    }

    [Fact]
    public void NewIndexNeedsNoFill()
    {
        using var db = new ContentDb(new SeekbeamStorage(_dir));
        Assert.False(db.LexiconBackfillPending);
    }
}
