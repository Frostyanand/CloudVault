using CloudVault.Core.Google;
namespace CloudVault.Core.Index;

/// <summary>Spec 10.1 step 4: keep only items reachable from the root, folders before their children.</summary>
public static class TreeBuilder
{
    public static List<DriveFile> Build(IEnumerable<DriveFile> all, string rootId)
    {
        var byParent = new Dictionary<string, List<DriveFile>>();
        foreach (var f in all)
        {
            if (f.Id == rootId) continue;
            var p = f.Parents.FirstOrDefault();
            if (p is null) continue;
            if (!byParent.TryGetValue(p, out var l)) byParent[p] = l = [];
            l.Add(f);
        }
        var result = new List<DriveFile>();
        var seen = new HashSet<string> { rootId };
        var queue = new Queue<string>();
        queue.Enqueue(rootId);
        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            if (!byParent.TryGetValue(id, out var kids)) continue;
            foreach (var k in kids)
            {
                if (!seen.Add(k.Id)) continue;           // cycle / duplicate guard
                result.Add(k);
                if (k.IsFolder) queue.Enqueue(k.Id);
            }
        }
        return result;                                     // BFS: every parent precedes its children
    }
}
