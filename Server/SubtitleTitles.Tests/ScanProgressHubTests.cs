using Xunit;

namespace Jellyfin.Plugin.MaftySubtitleTitles.Tests;

[Collection("ScanProgressHub")]
public sealed class ScanProgressHubTests
{
    [Fact]
    public async Task ScanProgressHubBroadcastsItemAndTrackEventsInOrder()
    {
        var (subId, reader, _) = ScanProgressHub.Subscribe();
        try
        {
            var posterId = Guid.NewGuid();
            var sourceId = Guid.NewGuid();
            var runScope = ScanProgressHub.BeginFullRun("subtitle", 3);
            ScanProgressHub.ItemStarted("subtitle", posterId, sourceId, posterId, "超凡蜘蛛侠2", "asm2.mkv", 8, 0, 3, "bitmapOcr");
            ScanProgressHub.TrackStarted("subtitle", posterId, sourceId, "超凡蜘蛛侠2", "asm2.mkv", 9, 1, 8, "PGSSUB", "bitmapOcr");
            ScanProgressHub.TrackDone("subtitle", posterId, sourceId, "超凡蜘蛛侠2", "asm2.mkv", 9, 1, 8, "PGSSUB", "简体中文", "Full", "detected");
            ScanProgressHub.ItemDone("subtitle", posterId, sourceId, posterId, "超凡蜘蛛侠2", "asm2.mkv", 1, 3, detectedCount: 8, effectsCount: 1, issueCount: 0, subtitleState: "ok");
            ScanProgressHub.EndRun(runScope, "subtitle", "Completed", 3, 3);

            var types = new List<string>();
            while (reader.TryRead(out var ev)) types.Add(ev.Type);
            Assert.Equal(["scan_started", "item_started", "track_started", "track_done", "item_done", "scan_finished"], types);

            var snap = ScanProgressHub.GetSnapshot();
            Assert.False(snap.Active);
            Assert.Equal(3, snap.DoneItems);
            Assert.True(snap.RecentEvents.Length >= 3);
        }
        finally
        {
            ScanProgressHub.Unsubscribe(subId);
        }
        await Task.CompletedTask;
    }

    [Fact]
    public async Task ScanProgressHubIsolatesConcurrentStandaloneFromFullRun()
    {
        var fullScope = ScanProgressHub.BeginFullRun("subtitle", totalItems: 10);
        try
        {
            var fullPoster = Guid.NewGuid();
            var fullSource = Guid.NewGuid();
            ScanProgressHub.ItemStarted("subtitle", fullPoster, fullSource, null, "FullMovie", "full.mkv", 2, doneItems: 3, totalItems: 10, "textSample");

            // 并发独立单源任务在异步子上下文启动与结束，不得覆写全库进度或提前停止全库看板。
            await Task.Run(() =>
            {
                var standaloneScope = ScanProgressHub.BeginStandaloneRun("subtitle", totalItems: 1);
                Assert.False(standaloneScope.OwnsProgress);
                ScanProgressHub.ItemStarted("subtitle", Guid.NewGuid(), Guid.NewGuid(), null, "Single", "single.mkv", 1, doneItems: 0, totalItems: 1, "textSample");
                ScanProgressHub.ItemDone("subtitle", Guid.NewGuid(), Guid.NewGuid(), null, "Single", "single.mkv", doneItems: 1, totalItems: 1);
                ScanProgressHub.EndRun(standaloneScope, "subtitle", "Completed", 1, 1);
            });

            var snap = ScanProgressHub.GetSnapshot();
            Assert.True(snap.Active);
            Assert.Equal(3, snap.DoneItems);
            Assert.Equal(10, snap.TotalItems);
            Assert.Equal("FullMovie", snap.CurrentItem?.Title);
        }
        finally
        {
            ScanProgressHub.EndRun(fullScope, "subtitle", "Completed", 10, 10);
        }

        Assert.False(ScanProgressHub.IsActive);
    }

    [Fact]
    public async Task ScanProgressHubPreservesOwnershipAndActiveStateAcrossOverlappingFullRuns()
    {
        ScanProgressHub.ResetForTests();
        var (subId, reader, _) = ScanProgressHub.Subscribe();
        try
        {
            List<ScanProgressHub.ScanEvent> Drain()
            {
                var list = new List<ScanProgressHub.ScanEvent>();
                while (reader.TryRead(out var ev)) list.Add(ev);
                return list;
            }

            // 场景 1：subtitle 先启动，disc 重叠启动并先完成——disc 不得抢占面板，也不得把面板置为空闲。
            var subStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var discCanFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var discFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var subCanFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var subPoster = Guid.NewGuid();
            var subSource = Guid.NewGuid();
            var discPoster = Guid.NewGuid();
            var discSource = Guid.NewGuid();

            var subTask = Task.Run(async () =>
            {
                var scope = ScanProgressHub.BeginFullRun("subtitle", 10);
                try
                {
                    ScanProgressHub.ItemStarted("subtitle", subPoster, subSource, null, "Movie A", "a.mkv", 2, 0, 10, "textSample");
                    ScanProgressHub.ItemDone("subtitle", subPoster, subSource, null, "Movie A", "a.mkv", 1, 10, detectedCount: 2, subtitleState: "ok");
                    subStarted.SetResult();
                    await subCanFinish.Task;
                }
                finally
                {
                    ScanProgressHub.EndRun(scope, "subtitle", "Completed", 10, 10);
                }
            });

            await subStarted.Task;
            var discStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var discTask = Task.Run(async () =>
            {
                var scope = ScanProgressHub.BeginFullRun("disc", 3);
                try
                {
                    ScanProgressHub.ItemStarted("disc", discPoster, discSource, null, "Disc B", "b.iso", 0, 0, 3, "discProbe");
                    ScanProgressHub.ItemDone("disc", discPoster, discSource, null, "Disc B", "b.iso", 1, 3, discState: "dv", dolbyVisionLabel: "DV P7 FEL");
                    discStarted.SetResult();
                    await discCanFinish.Task;
                }
                finally
                {
                    ScanProgressHub.EndRun(scope, "disc", "Completed", 3, 3);
                    discFinished.SetResult();
                }
            });

            await discStarted.Task;
            var snapDuringOverlap = ScanProgressHub.GetSnapshot();
            Assert.True(snapDuringOverlap.Active);
            Assert.Equal("subtitle", snapDuringOverlap.TaskKind);
            Assert.Equal(1, snapDuringOverlap.DoneItems);
            Assert.Equal(10, snapDuringOverlap.TotalItems);
            Assert.DoesNotContain(Drain(), ev => ev.TaskKind == "disc");

            // disc 先完成：面板仍归属 subtitle，且不发出 scan_finished。
            discCanFinish.SetResult();
            await discFinished.Task;
            await discTask;

            var snapAfterDiscDone = ScanProgressHub.GetSnapshot();
            Assert.True(snapAfterDiscDone.Active);
            Assert.Equal("subtitle", snapAfterDiscDone.TaskKind);
            Assert.Equal(1, snapAfterDiscDone.DoneItems);
            Assert.DoesNotContain(Drain(), ev => ev.Type == "scan_finished");

            // subtitle 最后完成：此时才转为空闲并发出 scan_finished。
            subCanFinish.SetResult();
            await subTask;
            Assert.False(ScanProgressHub.GetSnapshot().Active);
            Assert.Contains(Drain(), ev => ev.Type == "scan_finished" && ev.TaskKind == "subtitle");

            // 场景 2：subtitle 先启动后被取消，仍在后台推进的 disc 接管面板，绝不显示空闲。
            var sub2Ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sub2CanCancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var disc2Progressed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var disc2CanContinue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var disc2Continued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var disc2CanFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var sub2Task = Task.Run(async () =>
            {
                var scope = ScanProgressHub.BeginFullRun("subtitle", 8);
                try
                {
                    sub2Ready.SetResult();
                    await sub2CanCancel.Task;
                }
                finally
                {
                    ScanProgressHub.EndRun(scope, "subtitle", "Cancelled", 1, 8);
                }
            });

            await sub2Ready.Task;
            var disc2Task = Task.Run(async () =>
            {
                var scope = ScanProgressHub.BeginFullRun("disc", 4);
                try
                {
                    ScanProgressHub.ItemStarted("disc", discPoster, discSource, null, "Disc C", "c.iso", 0, 1, 4, "discProbe");
                    ScanProgressHub.ItemDone("disc", discPoster, discSource, null, "Disc C", "c.iso", 2, 4, discState: "dv", dolbyVisionLabel: "DV P7 MEL");
                    disc2Progressed.SetResult();
                    await disc2CanContinue.Task;
                    ScanProgressHub.ItemDone("disc", discPoster, discSource, null, "Disc D", "d.iso", 3, 4, discState: "no-dv");
                    disc2Continued.SetResult();
                    await disc2CanFinish.Task;
                }
                finally
                {
                    ScanProgressHub.EndRun(scope, "disc", "Completed", 4, 4);
                }
            });

            await disc2Progressed.Task;
            Drain();

            // 取消前台 subtitle：面板应无缝切到 disc（2/4），保持 Active，且不发 scan_finished。
            sub2CanCancel.SetResult();
            await sub2Task;

            var takeoverEvents = Drain();
            Assert.DoesNotContain(takeoverEvents, ev => ev.Type == "scan_finished");
            Assert.Contains(takeoverEvents, ev => ev.Type == "scan_started" && ev.TaskKind == "disc" && ev.DoneItems == 2 && ev.TotalItems == 4);

            var snapAfterTakeover = ScanProgressHub.GetSnapshot();
            Assert.True(snapAfterTakeover.Active);
            Assert.Equal("disc", snapAfterTakeover.TaskKind);
            Assert.Equal(2, snapAfterTakeover.DoneItems);
            Assert.Equal(4, snapAfterTakeover.TotalItems);

            // 接管后 disc 的后续进度能实时推送，全部结束后才置为空闲。
            disc2CanContinue.SetResult();
            await disc2Continued.Task;
            Assert.Contains(Drain(), ev => ev.Type == "item_done" && ev.TaskKind == "disc" && ev.DoneItems == 3);

            disc2CanFinish.SetResult();
            await disc2Task;
            Assert.False(ScanProgressHub.GetSnapshot().Active);
            Assert.Contains(Drain(), ev => ev.Type == "scan_finished" && ev.TaskKind == "disc");
        }
        finally
        {
            ScanProgressHub.Unsubscribe(subId);
            ScanProgressHub.ResetForTests();
        }
    }
}
