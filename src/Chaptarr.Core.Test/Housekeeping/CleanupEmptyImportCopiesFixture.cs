using System;
using System.Collections.Generic;
using System.Linq;
using Chaptarr.Core.Test.Common;
using Dapper;
using NLog;
using NUnit.Framework;
using NzbDrone.Core.Books;
using NzbDrone.Core.Books.Events;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.History;
using NzbDrone.Core.Housekeeping.Housekeepers;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Qualities;

namespace Chaptarr.Core.Test.Housekeeping
{
    [TestFixture]
    [NonParallelizable]
    public class CleanupEmptyImportCopiesFixture
    {
        private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

        private sealed class Library
        {
            public readonly IMainDatabase Database;
            public readonly Author Author;
            public readonly Book Canonical;
            public readonly List<object> Published = new();

            public Library(IMainDatabase database)
            {
                Database = database;
                Author = new BasicRepository<Author>(database, null).Insert(new Author
                { Name = "Nora Roberts", CleanName = "noraroberts", SortName = "roberts, nora", TitleSlug = "nora-roberts", Path = "/library/Nora Roberts", Added = DateTime.UtcNow });
                Canonical = new BookRepository(database, null).Insert(new Book { AuthorId = Author.Id, Title = "The Collector", CleanTitle = "thecollector", TitleSlug = "the-collector",
                    BaseBookId = "hc:159060", HardcoverBookId = "hc:159060", MediaType = BookMediaType.Ebook, EbookMonitored = false, AnyEditionOk = true,
                    AddOptions = new AddBookOptions { AddType = BookAddType.Automatic }, Added = DateTime.UtcNow.AddDays(-10) });
                new BasicRepository<Edition>(database, null).Insert(new Edition { BookId = Canonical.Id, Title = "The Collector", ForeignEditionId = "hc:1-ebook", ReadingFormatId = 3, Monitored = true });
            }

            public Book AddCopy(string suffix, DateTime added, BookAddType addType = BookAddType.Automatic, bool manualEdition = false, string baseBookId = "hc:159060")
            {
                var copy = new BookRepository(Database, null).Insert(new Book { AuthorId = Author.Id, Title = "The Collector", CleanTitle = "thecollector",
                    TitleSlug = "the-collector_copy_" + suffix, BaseBookId = baseBookId, HardcoverBookId = "hc:159060", MediaType = BookMediaType.Ebook,
                    UnitKeyHash = "unit-" + suffix, EbookMonitored = true, AnyEditionOk = true, AddOptions = new AddBookOptions { AddType = addType }, Added = added });
                copy.Editions = new List<Edition>
                {
                    new BasicRepository<Edition>(Database, null).Insert(new Edition { BookId = copy.Id, Title = "The Collector",
                        ForeignEditionId = "hc:1-ebook", ReadingFormatId = 3, Monitored = true, ManualAdd = manualEdition })
                };
                return copy;
            }

            public void AddFile(Edition edition) =>
                new BasicRepository<BookFile>(Database, null).Insert(new BookFile { EditionId = edition.Id, Path = $"/library/Nora Roberts/{edition.Id}/book.epub", Size = 1,
                    Quality = new QualityModel(), MediaInfo = new(), Modified = DateTime.UtcNow, DateAdded = DateTime.UtcNow });

            public void AddHistory(Book book, DateTime date) =>
                new HistoryRepository(Database, null).Insert(new EntityHistory { AuthorId = Author.Id, BookId = book.Id, EditionId = book.Editions[0].Id, DownloadId = "dl-" + book.Id,
                    EventType = EntityHistoryEventType.Grabbed, Date = date, SourceTitle = "Nora Roberts Collection", Quality = new QualityModel(), Data = new() });

            public void Clean()
            {
                var events = InterfaceProxy.Proxy<IEventAggregator>((method, args) =>
                {
                    if (method.Name == nameof(IEventAggregator.PublishEvent))
                    {
                        Published.Add(args[0]);
                    }

                    return null;
                });
                new CleanupEmptyImportCopies(Database, new EditionSelector(Logger), events, Logger).Clean();
            }

            public List<int> BookIds()
            {
                using var connection = Database.OpenConnection();
                return connection.Query<int>("SELECT \"Id\" FROM \"Books\" ORDER BY \"Id\"").ToList();
            }

            public int HistoryBookId()
            {
                using var connection = Database.OpenConnection();
                return connection.QuerySingle<int>("SELECT \"BookId\" FROM \"History\"");
            }
        }

        [Test]
        public void should_fold_old_empty_copy_into_book_and_keep_book_monitoring([Values(false, true)] bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var library = new Library(database);
                var copy = library.AddCopy("1", DateTime.UtcNow.AddDays(-3));
                library.AddHistory(copy, DateTime.UtcNow.AddDays(-3));

                library.Clean();

                Assert.Multiple(() =>
                {
                    Assert.That(library.BookIds(), Is.EqualTo(new[] { library.Canonical.Id }));
                    Assert.That(library.HistoryBookId(), Is.EqualTo(library.Canonical.Id));
                    Assert.That(new BookRepository(database, null).Get(library.Canonical.Id).EbookMonitored, Is.False, "an empty copy must not re-monitor the book");
                    var changed = library.Published.OfType<LibraryIdentityChangedEvent>().Single();
                    Assert.That(changed.RemovedBookIds, Is.EquivalentTo(new[] { copy.Id }));
                    Assert.That(changed.AuthorIds, Is.EquivalentTo(new[] { library.Author.Id }));
                });
            });
        }

        [Test]
        public void should_fold_many_empty_copies_of_the_same_book([Values(false, true)] bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var library = new Library(database);
                for (var i = 0; i < 5; i++)
                {
                    library.AddCopy(i.ToString(), DateTime.UtcNow.AddDays(-3));
                }

                library.Clean();

                Assert.That(library.BookIds(), Is.EqualTo(new[] { library.Canonical.Id }));
            });
        }

        [Test]
        public void should_keep_copies_that_are_in_use_or_intentional([Values(false, true)] bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var library = new Library(database);
                var withFile = library.AddCopy("file", DateTime.UtcNow.AddDays(-3));
                library.AddFile(withFile.Editions[0]);
                var recent = library.AddCopy("recent", DateTime.UtcNow);
                var recentHistory = library.AddCopy("grab", DateTime.UtcNow.AddDays(-3));
                library.AddHistory(recentHistory, DateTime.UtcNow);
                var manual = library.AddCopy("manual", DateTime.UtcNow.AddDays(-3), addType: BookAddType.Manual);
                var pinned = library.AddCopy("pinned", DateTime.UtcNow.AddDays(-3), manualEdition: true);
                var orphan = library.AddCopy("orphan", DateTime.UtcNow.AddDays(-3), baseBookId: "hc:999");

                library.Clean();

                Assert.That(library.BookIds(), Is.EquivalentTo(new[] { library.Canonical.Id, withFile.Id, recent.Id, recentHistory.Id, manual.Id, pinned.Id, orphan.Id }));
                Assert.That(library.Published, Is.Empty);
            });
        }

        [Test]
        public void should_prefer_book_with_files_as_survivor([Values(false, true)] bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var library = new Library(database);
                var second = new BookRepository(database, null).Insert(new Book { AuthorId = library.Author.Id, Title = "The Collector", CleanTitle = "thecollector",
                    TitleSlug = "the-collector-2", BaseBookId = "hc:159060", MediaType = BookMediaType.Ebook, AnyEditionOk = true, Added = DateTime.UtcNow.AddDays(-10) });
                var secondEdition = new BasicRepository<Edition>(database, null).Insert(new Edition { BookId = second.Id, Title = "The Collector", ForeignEditionId = "hc:2-ebook", ReadingFormatId = 3, Monitored = true });
                library.AddFile(secondEdition);
                var copy = library.AddCopy("1", DateTime.UtcNow.AddDays(-3));
                library.AddHistory(copy, DateTime.UtcNow.AddDays(-3));

                library.Clean();

                Assert.That(library.BookIds(), Is.EquivalentTo(new[] { library.Canonical.Id, second.Id }));
                Assert.That(library.HistoryBookId(), Is.EqualTo(second.Id));
            });
        }
    }
}
