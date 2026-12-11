using System;
using System.Collections.Generic;
using System.Linq;
using Dapper;
using NLog;
using NzbDrone.Core.Books;
using NzbDrone.Core.Books.Events;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Messaging.Events;

namespace NzbDrone.Core.Housekeeping.Housekeepers
{
    // Import creates one book copy per physical unit (folder) that matches a work. When the
    // copy's files are later deleted or moved, the empty copy stays behind and, if monitored,
    // shows up as missing and is searched again. Fold such copies back into their book.
    public class CleanupEmptyImportCopies : IHousekeepingTask
    {
        private static readonly TimeSpan MinimumAge = TimeSpan.FromDays(1);

        private readonly IMainDatabase _database;
        private readonly IEditionSelector _editionSelector;
        private readonly IEventAggregator _eventAggregator;
        private readonly Logger _logger;

        public CleanupEmptyImportCopies(IMainDatabase database, IEditionSelector editionSelector, IEventAggregator eventAggregator, Logger logger)
        {
            _database = database;
            _editionSelector = editionSelector;
            _eventAggregator = eventAggregator;
            _logger = logger;
        }

        private sealed class CopyRow
        {
            public int Id { get; set; }
            public int AuthorId { get; set; }
            public int MediaType { get; set; }
            public string BaseBookId { get; set; }
        }

        private sealed class TargetRow
        {
            public int Id { get; set; }
            public string TitleSlug { get; set; }
            public int FileCount { get; set; }
        }

        public void Clean()
        {
            var cutoff = DateTime.UtcNow - MinimumAge;
            var afterId = 0;
            while (true)
            {
                using var connection = _database.OpenConnection();
                // Skip recent copies and copies with recent history: an import may still be routing files to them.
                var copies = connection.Query<CopyRow>($@"SELECT c.""Id"", c.""AuthorId"", c.""MediaType"", c.""BaseBookId"" FROM ""Books"" c
                    WHERE c.""Id"" > @afterId AND c.""UnitKeyHash"" IS NOT NULL AND c.""BaseBookId"" IS NOT NULL AND c.""Added"" < @cutoff
                    AND NOT EXISTS (SELECT 1 FROM ""Editions"" e JOIN ""BookFiles"" f ON f.""EditionId"" = e.""Id"" WHERE e.""BookId"" = c.""Id"")
                    AND NOT EXISTS (SELECT 1 FROM ""History"" h WHERE h.""BookId"" = c.""Id"" AND h.""Date"" >= @cutoff)
                    ORDER BY c.""Id"" LIMIT {SqliteVariableLimit.MaxParameters}", new { afterId, cutoff }).ToList();
                if (copies.Count == 0) return;

                var merged = new List<(int Source, int Target, int AuthorId)>();
                using (var transaction = connection.BeginTransaction())
                {
                    var writer = new LibraryIdentityWriter(connection, transaction, _database.DatabaseType, _editionSelector);
                    foreach (var copy in copies)
                    {
                        var target = connection.Query<TargetRow>(@"SELECT b.""Id"", b.""TitleSlug"",
                            (SELECT COUNT(*) FROM ""Editions"" e JOIN ""BookFiles"" f ON f.""EditionId"" = e.""Id"" WHERE e.""BookId"" = b.""Id"") AS ""FileCount""
                            FROM ""Books"" b WHERE b.""AuthorId"" = @AuthorId AND b.""MediaType"" = @MediaType AND b.""BaseBookId"" = @BaseBookId
                            AND b.""UnitKeyHash"" IS NULL", copy, transaction)
                            .Where(book => !IsVariantSlug(book.TitleSlug))
                            .OrderByDescending(book => book.FileCount > 0)
                            .ThenBy(book => book.Id)
                            .FirstOrDefault();
                        if (target == null) continue;

                        // User-marked copies (manual add, pinned edition) are intentional and stay.
                        var source = connection.QuerySingle<Book>(@"SELECT * FROM ""Books"" WHERE ""Id"" = @Id", copy, transaction);
                        source.Editions = connection.Query<Edition>(@"SELECT * FROM ""Editions"" WHERE ""BookId"" = @Id", copy, transaction).ToList();
                        if (!BookIdentity.IsEmptyImportCopy(source, hasFiles: false)) continue;

                        if (writer.MergeBook(copy.Id, target.Id, absorbEmptyImportCopy: true)) merged.Add((copy.Id, target.Id, copy.AuthorId));
                    }

                    transaction.Commit();
                }

                if (merged.Count > 0)
                {
                    _logger.Info("Removed {0} empty import copies of books", merged.Count);
                    try
                    {
                        _eventAggregator.PublishEvent(new LibraryIdentityChangedEvent(merged.Select(m => m.AuthorId).Distinct(),
                            merged.SelectMany(m => new[] { m.Source, m.Target }).Distinct(), merged.Select(m => m.Source)));
                    }
                    catch (Exception ex)
                    {
                        _logger.Warn(ex, "Empty book copies removed, but a reader could not refresh; the next poll/read will retry");
                    }
                }

                afterId = copies[^1].Id;
            }
        }

        private static bool IsVariantSlug(string slug) =>
            !string.IsNullOrWhiteSpace(slug) &&
            (slug.Contains("_copy_", StringComparison.OrdinalIgnoreCase) || slug.Contains("_wanted_", StringComparison.OrdinalIgnoreCase));
    }
}
