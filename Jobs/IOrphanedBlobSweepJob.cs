using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace api.Jobs
{
    public interface IOrphanedBlobSweepJob
    {
        Task RunAsync(CancellationToken ct);
    }
} 