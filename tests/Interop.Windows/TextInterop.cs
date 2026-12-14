using System.Threading.Channels;
using LocalBridge.Windows.Connection;

internal static class TextInterop
{
    public static async Task VerifyReceivedAsync()
    {
        const string original = "  测试第一行\r\n\r\n第二行 🔗  ";
        const string url = "  https://example.test/receive?source=fixture#link  ";
        var peer = new string('a', 64);
        var association = new string('b', 64);
        var first = new Packet("text") { Id = Guid.NewGuid().ToString("D"), Value = original };
        var second = new Packet("text") { Id = Guid.NewGuid().ToString("D"), Value = url };
        var denied = new Packet("text") { Id = Guid.NewGuid().ToString("D"), Value = "Denied fixture" };
        var root = Directory.CreateTempSubdirectory("LocalBridge-TextInterop-");
        var history = Path.Combine(root.FullName, "history");
        var responses = Channel.CreateUnbounded<Packet>();
        var link = new TextLink(peer, association, "Text fixture", () => true, packet => responses.Writer.TryWrite(packet),
            () => responses.Writer.TryComplete(new IOException("Fixture link closed unexpectedly.")));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));

        async Task ExpectAckAsync(Packet offered, bool allowed)
        {
            var response = await responses.Reader.ReadAsync(timeout.Token);
            Check(response.T == "textAck" && response.Id == offered.Id && response.Allow == allowed,
                "Unexpected inbound acknowledgement.");
        }

        try
        {
            var arrivals = new List<(string Text, bool PublishedAndSaved)>();
            await using (var transfers = new TextTransfers(history))
            {
                var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                transfers.Received += text =>
                {
                    var record = transfers.Snapshot.FirstOrDefault(item => item.Incoming && item.Text == text);
                    arrivals.Add((text, record is { Phase: TransferPhase.Completed } &&
                        File.Exists(Path.Combine(history, $"in-{peer}-{association}-{record.Id:N}.json"))));
                };
                transfers.Changed += () =>
                {
                    if (transfers.Snapshot.Any(item => !item.Incoming && item.Phase == TransferPhase.Completed))
                        completed.TrySetResult();
                };

                Check(transfers.Attach(link), "Attach the text fixture.");
                transfers.OnPacket(link, first);
                transfers.OnPacket(link, second);
                transfers.OnPacket(link, first);
                await ExpectAckAsync(first, true);
                await ExpectAckAsync(second, true);
                await ExpectAckAsync(first, true);

                var deniedLink = link with { ReceivePermission = () => false };
                Check(transfers.Attach(deniedLink), "Attach the explicitly denied fixture.");
                transfers.OnPacket(deniedLink, denied);
                await ExpectAckAsync(denied, false);
                Check(transfers.Snapshot.All(item => item.Text != denied.Value), "Rejected text entered history.");

                Check(transfers.Attach(link), "Restore the permitted text fixture.");
                var outgoing = transfers.Send(peer, association, "Text fixture", "Outgoing fixture");
                var offer = await responses.Reader.ReadAsync(timeout.Token);
                Check(outgoing is not null && offer.T == "text" && offer.Id == outgoing.Value.ToString("D"),
                    "Outgoing text was not offered.");
                transfers.OnPacket(link, new Packet("textAck") { Id = offer.Id, Allow = true });
                await completed.Task.WaitAsync(timeout.Token);
            }
            Check(arrivals.SequenceEqual([(original, true), (url, true)]),
                "Expected each accepted original in order, after its history and receipt were saved.");

            var reopenedArrivals = new List<string>();
            await using (var reopened = new TextTransfers(history))
            {
                reopened.Received += reopenedArrivals.Add;
                var oldRecord = reopened.Snapshot.Single(item => item.Incoming && item.Text == original);
                Check(reopened.Snapshot.Any(item => item.Incoming && item.Text == url), "Reopen the saved link.");
                Check(reopened.Attach(link), "Attach a fixture to reopened history.");
                reopened.OnPacket(link, first);
                await ExpectAckAsync(first, true);
                Check(await reopened.DeleteRecordAsync(oldRecord).WaitAsync(timeout.Token), "Hide the first record.");
                reopened.OnPacket(link, first);
                await ExpectAckAsync(first, true);
                Check(reopened.Snapshot.All(item => item.Id != oldRecord.Id), "Retry restored a hidden record.");
            }
            Check(reopenedArrivals.Count == 0, "Reopened or hidden history was presented as a new arrival.");

            var blockedDirectory = Path.Combine(root.FullName, "blocked");
            File.WriteAllBytes(blockedDirectory, []);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blockedLink = link with { Close = () => closed.TrySetResult() };
            var failedArrivals = new List<string>();
            await using (var blocked = new TextTransfers(blockedDirectory))
            {
                blocked.Received += failedArrivals.Add;
                Check(blocked.Attach(blockedLink), "Attach the storage failure fixture.");
                blocked.OnPacket(blockedLink, first);
                await closed.Task.WaitAsync(timeout.Token);
                Check(blocked.Snapshot.Count == 0 && !responses.Reader.TryRead(out _),
                    "Unsaved text was acknowledged or entered history.");
            }
            Check(failedArrivals.Count == 0, "An unsaved text triggered a receive event.");
            Console.WriteLine("WINDOWS TEXT_RECEIVED_PERSISTENCE_ORDER_DUPLICATES_DENIAL_HISTORY_OUTBOUND PASS");
        }
        finally
        {
            var temporaryRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            if (string.Equals(root.Parent?.FullName, temporaryRoot, StringComparison.OrdinalIgnoreCase) &&
                (root.Attributes & FileAttributes.ReparsePoint) == 0) root.Delete(recursive: true);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
