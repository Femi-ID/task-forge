using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using api.Data;
using api.Interfaces;
using Hangfire;
using Microsoft.EntityFrameworkCore;

namespace api.Jobs
{
    public class OrphanedBlobSweepJob(
        AppDbContext context,
        IFileStorage storage,
        ILogger<OrphanedBlobSweepJob> logger) : IOrphanedBlobSweepJob
    {
        // Jobs that could be invoked more than once overlapping (e.g. if the previous run took longer than the
        // cron interval) need to be made safe against that. [DisableConcurrentExecution] holds a Hangfire-managed
        // lock while the job runs — if the cron fires again while one is still running, the second gets queued
        // and waits. 10-minute timeout on the lock itself means a truly-stuck job won't block forever.
        [DisableConcurrentExecution(timeoutInSeconds: 60 * 10)] // locks current active job for 10 mins
        public async Task RunAsync(CancellationToken ct) //this deletes orphaned blobs from the S3 storage
        {
            logger.LogInformation("Orphan blob sweep starting");

            // only consider the blob older than 1 hour to ensure their db row has been committed/saved
            var cutoff = DateTime.UtcNow.AddHours(-1);
            var allBlobs = await storage.ListAllKeysAsync("workspaces/", ct);
            var candidateBlobs = allBlobs.Where(b => b.LastModified < cutoff).ToList();

            // Both sources in one union. HashSet for O(1) lookup during the comparison below.
            var knownKeys = await context.Attachments.Select(a => a.StorageKey)
                .Union(context.Workspaces.Where(w => w.LogoStorageKey != null).Select(w => w.LogoStorageKey!))
                .ToHashSetAsync(ct);

            // get orphaned blobs
            var orphanedBlobs = candidateBlobs.Where(b => !knownKeys.Contains(b.Key)).ToList();
            logger.LogInformation("Found {Orphans} orphan blobs out of {Total} candidates", orphanedBlobs.Count, candidateBlobs.Count);

            foreach (var (key, _) in orphanedBlobs)
            {
                try
                {
                    await storage.DeleteAsync(key, ct);
                    logger.LogInformation("Deleted orphan blob {Key}", key);
                }
                catch (Exception ex)
                {
                    // Don't abort the whole sweep because one delete failed; log and continue. Next run will try again.
                    logger.LogWarning(ex, "Failed to delete orphan blob {Key}", key);
                }
            }
            logger.LogInformation("Orphan blob sweep complete");
        }
    }
}