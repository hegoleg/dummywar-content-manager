using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DWCM.Core;

public sealed class BuildStore
{
    private readonly AppPaths _paths;
    public BuildStore(AppPaths paths) { _paths = paths; }

    public List<BuildDefinition> All()
    {
        var list = Json.Read<List<BuildDefinition>>(_paths.BuildsFile) ?? new List<BuildDefinition>();
        foreach (var b in list)
        {
            if (b.GameKind == GameKind.Legacy)
            {
                b.BuildRoot = Path.Combine(_paths.BuildsDir, "legacy", b.Id, "game");
            }
        }
        return list.OrderBy(b => b.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public void SaveAll(IEnumerable<BuildDefinition> builds)
    {
        Json.Write(_paths.BuildsFile, builds.ToList());
    }

    public BuildDefinition Create(string name, GameKind kind, string gameRoot, LegacyLoader loader)
    {
        var b = new BuildDefinition
        {
            Id = ModStore.Slug(name) + "-" + Guid.NewGuid().ToString("N")[..6],
            Name = name.Trim(),
            GameKind = kind,
            GameRoot = gameRoot,
            Loader = loader,
            ProfileName = kind == GameKind.Modern ? name.Trim() : "",
            UpdatedAt = DateTimeOffset.Now
        };
        if (kind == GameKind.Legacy)
            b.BuildRoot = Path.Combine(_paths.BuildsDir, "legacy", b.Id, "game");
        var all = All();
        all.Add(b);
        SaveAll(all);
        return b;
    }

    public void Save(BuildDefinition build)
    {
        build.UpdatedAt = DateTimeOffset.Now;
        var all = All();
        var i = all.FindIndex(b => b.Id == build.Id);
        if (i >= 0) all[i] = build; else all.Add(build);
        SaveAll(all);
    }

    public void Delete(string id)
    {
        var all = All().Where(b => b.Id != id).ToList();
        SaveAll(all);
        try
        {
            var dir = Path.Combine(_paths.BuildsDir, "legacy", id);
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
        catch (Exception ex) { Log.Warn("delete build dir: " + ex.Message); }
    }
}
