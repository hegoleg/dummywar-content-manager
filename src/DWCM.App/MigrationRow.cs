using System;
using DWCM.Core;

namespace DWCM.App;

public sealed class MigrationRow
{
    public required MigrationReport Report { get; init; }
    public string Title => Report.Title;
    public string Verdict => Report.Verdict;
    public string Counts => Report.CountsText;
    public string Created => Report.CreatedAt.ToString("dd.MM HH:mm");

    public override string ToString() => Title;
}
