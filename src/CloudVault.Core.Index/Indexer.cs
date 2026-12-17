using CloudVault.Core.Google;
namespace CloudVault.Core.Index;

public interface ICrawlStore
{
    string? PageToken { get; set; }                 // accounts.page_token
    string? CrawlNextPage { get; set; }             // accounts.crawl_next_page
    string CrawlState { get; set; }                 // NONE|RUNNING|DONE
    /// <summary>One transaction: buffer rows + the next-page cursor.</summary>
    void AppendPage(IReadOnlyList<DriveFile> files, string? nextPage);
    IEnumerable<DriveFile> ReadBuffer();
    /// <summary>One transaction: insert the tree, run the name mapper, clear the buffer, set DONE.</summary>
    void CommitTree(IReadOnlyList<DriveFile> orderedItems);
}

public sealed record CrawlProgress(int Items, int Pages, TimeSpan Elapsed);

/// <summary>Spec 10.1: first full crawl with resume.</summary>
public sealed class Indexer(IDriveGateway gateway, ICrawlStore store, string rootDriveId)
{
    public async Task CrawlAsync(IProgress<CrawlProgress>? progress, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        // 1. The start token comes FIRST so changes made during the crawl are replayed afterwards.
        if (store.CrawlState != "RUNNING" || store.PageToken is null)
        {
            store.PageToken = await gateway.GetStartPageTokenAsync(ct).ConfigureAwait(false);
            store.CrawlNextPage = null;
        }
        store.CrawlState = "RUNNING";

        int items = 0, pages = 0;
        var token = store.CrawlNextPage;
        do
        {
            ct.ThrowIfCancellationRequested();
            var page = await gateway.ListAllFilesAsync(token, ct).ConfigureAwait(false);
            store.AppendPage(page.Files, page.NextPageToken);       // buffer + cursor in one transaction
            token = page.NextPageToken;
            items += page.Files.Count; pages++;
            progress?.Report(new CrawlProgress(items, pages, DateTime.UtcNow - started));
        } while (token is not null);

        var tree = TreeBuilder.Build(store.ReadBuffer(), rootDriveId);
        store.CommitTree(tree);
    }
}
