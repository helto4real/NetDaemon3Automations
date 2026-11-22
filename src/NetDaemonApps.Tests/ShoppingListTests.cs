using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace NetDaemonApps.Tests;

public sealed class ShoppingListTests
{
    [Fact]
    public void Receipt_ShouldGroupAndMarkOnlyNewRows_WhenAnItemChangesDepartment()
    {
        var (items, added) = ShoppingList.Apply(
            [new(1, "Ärtor", "Frys", null, null), new(2, "Kaffe", "Skafferi", 1, "paket")],
            [new(1, "Konserverade ärtor", "Skafferi", null, null), new(null, "kaffe", "Skafferi", null, null),
             new(null, "Bananer", "Frukt & grönt", 3, "st")]);

        var receipt = ShoppingList.Render(items, added).Single();
        receipt.Should().Contain("✅ Bananer — 3 st").And.Contain("• Kaffe — 1 paket")
            .And.Contain("• Konserverade ärtor").And.NotContain("Frys");
        receipt.IndexOf("Frukt & grönt", StringComparison.Ordinal).Should()
            .BeLessThan(receipt.IndexOf("Skafferi", StringComparison.Ordinal));
        ShoppingList.Render(items).Single().Should().NotContain("✅");
    }

    [Fact]
    public void Render_ShouldFitTelegramLimits_WhenListSpansMultipleMessages()
    {
        var rows = Enumerable.Range(1, 120).Select(i => new ShoppingItem(i,
            new string('a', 85) + i, "Frys", null, null)).ToList();
        var pages = ShoppingList.Render(rows);
        pages.Count.Should().BeGreaterThan(1);
        pages.Should().OnlyContain(p => p.Length <= 4096 && p.StartsWith("Frys", StringComparison.Ordinal));
        pages.Sum(p => p.Count(c => c == '•')).Should().Be(rows.Count);
    }

    [Fact]
    public async Task Worker_ShouldSaveOnceAndDeliverPendingReceipt_WhenUpdateIsRedeliveredAfterRestart()
    {
        using var setup = new WorkerSetup();
        setup.Handler.Updates.Enqueue(Update(1, -88, "privat text från annan grupp"));
        setup.Handler.Updates.Enqueue(Update(2, -77, "ett paket kaffe"));
        setup.Handler.Updates.Enqueue(Update(2, -77, "ett paket kaffe"));
        setup.Handler.RepliesFromModel.Enqueue(ModelCalls(("add_item", new { name = "Kaffe", department = "Skafferi", quantity = 1, unit = "paket" })));

        using (var store = setup.Open())
        {
            var worker = setup.Worker(store);
            await worker.PollOnceAsync(default);
            await worker.PollOnceAsync(default);
            store.Read().Items.Single().Name.Should().Be("Kaffe");
            setup.Handler.FailNextSend = true;
            await Assert.ThrowsAsync<HttpRequestException>(() => worker.PollOnceAsync(default));
        }
        using (var store = setup.Open())
        {
            await setup.Worker(store).PollOnceAsync(default);
            store.Read().Items.Should().ContainSingle();
            store.Read().Pending.Should().BeEmpty();
        }

        setup.Handler.ModelRequests.Should().ContainSingle();
        setup.Handler.Receipts.Should().ContainSingle().Which.Should().Contain("✅ Kaffe");
        Encoding.UTF8.GetString(File.ReadAllBytes(setup.Path)).Should().NotContain("Kaffe");
    }

    [Fact]
    public async Task Worker_ShouldRemoveExactItem_WhenItsNameAlsoAppearsInTheDepartment()
    {
        using var setup = new WorkerSetup();
        using var store = setup.Open();
        var state = store.Read() with
        {
            Items = [new(4, "bröd", "Bröd", null, null), new(17, "kött", "Kött & chark", null, null),
                new(9, "mjölk", "Mejeri", 1, "liter"), new(10, "smör", "Mejeri", 2, "paket"),
                new(2, "spaghetti", "Skafferi", null, null)]
        };
        store.Save(state);
        setup.Handler.Updates.Enqueue(Update(7, -77, "ta bort kött"));
        setup.Handler.RepliesFromModel.Enqueue(ModelCalls(("remove_item", new { id = 2, name = "kött", requested_name = "kött" })));

        var worker = setup.Worker(store);
        await worker.PollOnceAsync(default);
        await worker.PollOnceAsync(default);

        store.Read().Items.Should().Equal(state.Items.Where(item => item.Id != 17));
        setup.Handler.Receipts.Should().ContainSingle().Which.Should().Contain("Borttaget").And.Contain("• kött");
        setup.Handler.ModelRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task Worker_ShouldSubtractOnceThenRemoveLastPackage_WhenTwoPackagesAreListed()
    {
        using var setup = new WorkerSetup();
        using var store = setup.Open();
        var butter = new ShoppingItem(8, "smör", "Mejeri", 2, "paket");
        var milk = new ShoppingItem(9, "mjölk", "Mejeri", 1, "liter");
        store.Save(store.Read() with { Items = [butter, milk] });
        var command = Update(10, -77, "ta bort ett paket smör");
        setup.Handler.Updates.Enqueue(command);
        setup.Handler.Updates.Enqueue(command);
        setup.Handler.Updates.Enqueue(Update(11, -77, "ta bort 1 paket smör"));

        var worker = setup.Worker(store);
        await worker.PollOnceAsync(default);
        await worker.PollOnceAsync(default);
        store.Read().Items.Should().Equal(butter with { Quantity = 1 }, milk);
        setup.Handler.Receipts.Should().ContainSingle().Which.ReplaceLineEndings("\n").Should()
            .Contain("Borttaget\n• smör — 1 paket").And.Contain("Mejeri\n• mjölk — 1 liter\n• smör — 1 paket");
        await worker.PollOnceAsync(default);
        store.Read().Items.Should().Equal(milk);
        setup.Handler.ModelRequests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("ta bort smör", 0)]
    [InlineData("ta bort 0,5 kg smör", 1.5)]
    public void Apply_ShouldRespectAmount_WhenRemovingFromAKnownQuantity(string command, double remaining)
    {
        ShoppingItem[] rows = [new(8, "smör", "Mejeri", 2, "kilo")];
        var removal = ShoppingList.FindExactRemoval(command, rows);
        removal.Should().NotBeNull();
        var (items, _) = ShoppingList.Apply(rows, [], [removal!]);
        if (remaining == 0) items.Should().BeEmpty();
        else items.Should().Equal(rows[0] with { Quantity = (decimal)remaining });
    }

    [Theory]
    [InlineData("ta bort 3 paket smör", 2)]
    [InlineData("ta bort en liter smör", 2)]
    [InlineData("ta bort ett paket smör", null)]
    public async Task Worker_ShouldKeepRow_WhenAmountCannotBeSubtracted(string command, int? quantity)
    {
        using var setup = new WorkerSetup();
        using var store = setup.Open();
        var butter = new ShoppingItem(8, "smör", "Mejeri", quantity, "paket");
        store.Save(store.Read() with { Items = [butter] });
        setup.Handler.Updates.Enqueue(Update(10, -77, command));

        var worker = setup.Worker(store);
        await worker.PollOnceAsync(default);
        store.Read().Items.Should().Equal(butter);
        store.Read().Pending.Should().ContainSingle().Which.Should().Contain("mängden och enheten");
    }

    [Fact]
    public async Task Worker_ShouldUseQuotedAmount_WhenModelOmitsQuantityInACombinedRequest()
    {
        using var setup = new WorkerSetup();
        using var store = setup.Open();
        var butter = new ShoppingItem(8, "smör", "Mejeri", 2, "paket");
        store.Save(store.Read() with { Items = [butter] });
        setup.Handler.Updates.Enqueue(Update(1, -77, "ta bort ett paket smör och lägg till kaffe"));
        setup.Handler.RepliesFromModel.Enqueue(ModelCalls(
            ("remove_item", new { id = 8, name = "smör", requested_name = "smör" }),
            ("add_item", new { name = "kaffe", department = "Skafferi" })));
        await setup.Worker(store).PollOnceAsync(default);
        store.Read().Items.Should().Equal(butter with { Quantity = 1 }, new ShoppingItem(9, "kaffe", "Skafferi", null, null));
    }

    [Fact]
    public async Task Worker_ShouldRemoveOnlyRequestedItem_WhenTelegramRedeliversTheMessage()
    {
        using var setup = new WorkerSetup();
        using var store = setup.Open();
        store.Save(store.Read() with { Items = [new(1, "Mjölk", "Mejeri", 2, "liter"), new(2, "Havremjölk", "Mejeri", null, null)] });
        var removal = Update(10, -77, "Kan du ta bort mjölk från listan?");
        setup.Handler.Updates.Enqueue(removal);
        setup.Handler.Updates.Enqueue(removal);
        setup.Handler.Updates.Enqueue(Update(11, -77, "Visa inköpslistan"));
        setup.Handler.RepliesFromModel.Enqueue(ModelCalls(("remove_item", new { id = 1, name = "Mjölk", requested_name = "mjölk" })));

        var worker = setup.Worker(store);
        for (var i = 0; i < 4; i++) await worker.PollOnceAsync(default);

        store.Read().Items.Should().ContainSingle().Which.Name.Should().Be("Havremjölk");
        setup.Handler.ModelRequests.Should().ContainSingle().Which.Should().Contain("remove_item");
        setup.Handler.Receipts.Select(text => text.ReplaceLineEndings("\n")).Should().Equal(
            "Borttaget\n• Mjölk\n\nMejeri\n• Havremjölk", "Mejeri\n• Havremjölk");
    }

    [Theory]
    [InlineData(1, "Mjölk", true)]
    [InlineData(1, "Havremjölk", false)]
    [InlineData(99, "Mjölk", false)]
    public async Task Worker_ShouldCommitOnlyValidRemoval_WhenOneItemRemains(int id, string name, bool valid)
    {
        using var setup = new WorkerSetup();
        using var store = setup.Open();
        store.Save(store.Read() with { Items = [new(1, "Mjölk", "Mejeri", null, null)] });
        setup.Handler.Updates.Enqueue(Update(20, -77, "stryk mjölken"));
        setup.Handler.RepliesFromModel.Enqueue(ModelCalls(("remove_item", new { id, name, requested_name = "mjölken" })));

        var worker = setup.Worker(store);
        await worker.PollOnceAsync(default);
        await worker.PollOnceAsync(default);

        if (valid)
        {
            store.Read().Items.Should().BeEmpty();
            setup.Handler.Receipts.Should().ContainSingle().Which.Should().Contain("Inköpslistan är tom.");
        }
        else
        {
            store.Read().Items.Should().ContainSingle().Which.Name.Should().Be("Mjölk");
            setup.Handler.Receipts.Should().ContainSingle().Which.Should().NotContain("Borttaget");
        }
    }

    [Theory]
    [InlineData("mjölken")]
    [InlineData("Mellanmjölk")]
    public async Task Worker_ShouldKeepBothVariants_WhenRemovalIsAmbiguousOrModelInventsQualifier(string requested)
    {
        using var setup = new WorkerSetup();
        using var store = setup.Open();
        store.Save(store.Read() with { Items = [new(1, "Mellanmjölk", "Mejeri", null, null), new(2, "Laktosfri mjölk", "Mejeri", null, null)] });
        setup.Handler.Updates.Enqueue(Update(30, -77, "ta bort mjölken"));
        setup.Handler.RepliesFromModel.Enqueue(ModelCalls(("remove_item", new { id = 1, name = "Mellanmjölk", requested_name = requested })));
        var worker = setup.Worker(store);
        await worker.PollOnceAsync(default);
        await worker.PollOnceAsync(default);

        store.Read().Items.Should().HaveCount(2);
        setup.Handler.Receipts.Should().ContainSingle().Which.Should().Contain("Vilken vara");
    }

    [Fact]
    public void ValidateRemoval_ShouldKeepItem_WhenModelContradictsANegatedInstruction()
    {
        var action = () => ShoppingList.ValidateRemoval(new(3, "Bananer", "bananerna"),
            "Ta inte bort bananerna", [new(3, "Bananer", "Frukt & grönt", null, null)]);
        action.Should().Throw<UnclearShoppingRemovalException>().WithMessage("Varorna står kvar*");
    }

    [Fact]
    public async Task Worker_ShouldShowAndResetSavedList_WhenAiIsPaused()
    {
        using var setup = new WorkerSetup();
        using var store = setup.Open();
        store.Save(store.Read() with { Items = [new(1, "Kaffe", "Skafferi", 1, "paket")] });
        setup.Handler.Updates.Enqueue(Update(1, -77, "ska vi börja på en ny lista?"));
        setup.Handler.Updates.Enqueue(Update(2, -77, "visa inköpslistan"));
        setup.Handler.Updates.Enqueue(Update(3, -77, "NY LISTA"));
        var worker = setup.Worker(store, aiEnabled: false);

        for (var i = 0; i < 4; i++) await worker.PollOnceAsync(default);

        setup.Handler.ModelRequests.Should().BeEmpty();
        setup.Handler.Receipts[0].Should().Be("AI-tolkningen är pausad.");
        setup.Handler.Receipts[1].Should().Contain("Kaffe — 1 paket").And.NotContain("✅");
        setup.Handler.Receipts[2].Should().Be("En ny, tom inköpslista är klar.");
        store.Read().Items.Should().BeEmpty();
    }

    [Fact]
    public async Task Worker_ShouldRejectWholeBatchAndRunCommands_WhenModelReturnsInvalidToolArguments()
    {
        using var setup = new WorkerSetup();
        setup.Handler.RepliesFromModel.Enqueue(ModelCalls(
            ("add_item", new { name = "Bananer", department = "Frukt & grönt" }),
            ("update_item", new { id = 123, name = "Okänd", department = "Frys" })));
        setup.Handler.Updates.Enqueue(Update(1, -77, "bananer och ändra ärtor"));
        setup.Handler.Updates.Enqueue(Update(2, -77, "Visa inköpslistan"));
        setup.Handler.Updates.Enqueue(Update(3, -77, "Ny lista"));

        using var store = setup.Open();
        var worker = setup.Worker(store);
        for (var i = 0; i < 4; i++) await worker.PollOnceAsync(default);
        store.Read().Items.Should().BeEmpty();
        setup.Handler.Receipts.Should().Equal("Kunde inte tolka meddelandet. Listan är oförändrad. Försök igen.",
            "Inköpslistan är tom.", "En ny, tom inköpslista är klar.");
        setup.Handler.ModelRequests.Should().ContainSingle();
    }

    [Fact]
    public async Task Worker_ShouldTranscribeOnceAndSendHeardReceipt_WhenVoiceIsRedelivered()
    {
        using var setup = new WorkerSetup();
        using var store = setup.Open();
        store.Save(store.Read() with { Items = [new(1, "Bananer", "Frukt & grönt", null, null)] });
        var voice = VoiceUpdate();
        setup.Handler.Updates.Enqueue(voice);
        setup.Handler.Updates.Enqueue(voice);
        const string transcript = "Lägg till mjölk och stryk bananerna.";
        setup.Handler.RepliesFromModel.Enqueue(Transcription(transcript));
        setup.Handler.RepliesFromModel.Enqueue(ModelCalls(
            ("add_item", new { name = "Mjölk", department = "Mejeri" }),
            ("remove_item", new { id = 1, name = "Bananer", requested_name = "bananerna" })));

        var worker = setup.Worker(store);
        await worker.PollOnceAsync(default);
        await worker.PollOnceAsync(default);

        store.Read().Items.Should().ContainSingle().Which.Name.Should().Be("Mjölk");
        setup.Handler.Receipts.Should().ContainSingle().Which.Should().StartWith($"Jag hörde ”{transcript}”")
            .And.Contain("Borttaget").And.Contain("✅ Mjölk");
        setup.Handler.FileRequests.Should().Be(1);
        setup.Handler.ModelRequests.Should().HaveCount(2);
        setup.Handler.ModelPaths.Should().Equal("/api/v1/audio/transcriptions", "/api/v1/chat/completions");
        using var request = JsonDocument.Parse(setup.Handler.ModelRequests[0]);
        request.RootElement.GetProperty("model").GetString().Should().Be("elevenlabs/scribe-v2");
        request.RootElement.GetProperty("language").GetString().Should().Be("sv");
        var audio = request.RootElement.GetProperty("input_audio");
        audio.GetProperty("format").GetString().Should().Be("ogg");
        audio.GetProperty("data").GetBytesFromBase64().Should().Equal(setup.Handler.Audio);
        setup.Handler.ModelRequests[0].Should().NotContain("Bananer").And.NotContain("api.telegram.org");
        using var chat = JsonDocument.Parse(setup.Handler.ModelRequests[1]);
        chat.RootElement.GetProperty("model").GetString().Should().Be("google/gemini-2.5-flash-lite");
        setup.Handler.ModelRequests[1].Should().NotContain("input_audio");
        var userContent = chat.RootElement.GetProperty("messages")[1].GetProperty("content").GetString();
        using var listMessage = JsonDocument.Parse(userContent!);
        listMessage.RootElement.GetProperty("message").GetString().Should().Be(transcript.TrimEnd('.'));
    }

    [Theory]
    [InlineData("Visa inköpslistan.", false)]
    [InlineData("Ny lista!", true)]
    public async Task Worker_ShouldHandleSpokenCommand_WhenTranscriberAddsPunctuation(string transcript, bool clearsList)
    {
        using var setup = new WorkerSetup();
        using var store = setup.Open();
        store.Save(store.Read() with { Items = [new(1, "Kaffe", "Skafferi", null, null)] });
        setup.Handler.Updates.Enqueue(VoiceUpdate());
        setup.Handler.RepliesFromModel.Enqueue(Transcription(transcript));

        var worker = setup.Worker(store);
        await worker.PollOnceAsync(default);
        await worker.PollOnceAsync(default);

        setup.Handler.ModelRequests.Should().ContainSingle();
        store.Read().Items.Should().HaveCount(clearsList ? 0 : 1);
        setup.Handler.Receipts.Should().ContainSingle().Which.Should().Contain(clearsList ? "tom inköpslista" : "Kaffe");
    }

    [Theory]
    [InlineData(true, -88, false)]
    [InlineData(true, -77, true)]
    [InlineData(false, -77, false)]
    public async Task Worker_ShouldSkipDownload_WhenVoiceIsOutsideGroupFromBotOrAiPaused(bool ai, long chat, bool bot)
    {
        using var setup = new WorkerSetup();
        using var store = setup.Open();
        setup.Handler.Updates.Enqueue(VoiceUpdate(chat, bot));
        var worker = setup.Worker(store, ai);
        await worker.PollOnceAsync(default);
        await worker.PollOnceAsync(default);

        setup.Handler.FileRequests.Should().Be(0);
        setup.Handler.ModelRequests.Should().BeEmpty();
        setup.Handler.Receipts.Should().HaveCount(ai ? 0 : 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Worker_ShouldKeepListAndContinue_WhenAudioCannotBeRead(bool downloadFails)
    {
        using var setup = new WorkerSetup();
        using var store = setup.Open();
        store.Save(store.Read() with { Items = [new(1, "Kaffe", "Skafferi", null, null)] });
        setup.Handler.DownloadFails = downloadFails;
        setup.Handler.Updates.Enqueue(VoiceUpdate());
        setup.Handler.Updates.Enqueue(Update(2, -77, "Visa inköpslistan"));
        if (!downloadFails) setup.Handler.RepliesFromModel.Enqueue(Transcription(null));
        var worker = setup.Worker(store);
        for (var i = 0; i < 3; i++) await worker.PollOnceAsync(default);

        setup.Handler.ModelRequests.Should().HaveCount(downloadFails ? 0 : 1);
        setup.Handler.Receipts[0].Should().Contain("Kunde inte tyda");
        setup.Handler.Receipts[1].Should().Contain("Kaffe");
    }

    private static object VoiceUpdate(long chat = -77, bool bot = false) => new
    {
        update_id = 1,
        message = new
        {
            message_id = 1,
            voice = new { file_id = "voice-file", duration = 2 },
            from = new { is_bot = bot },
            chat = new { id = chat, type = "supergroup" }
        }
    };

    private static object Transcription(string? transcript) => new
    {
        text = transcript
    };

    private static object Update(int id, long chatId, string text) => new
    {
        update_id = id,
        message = new { message_id = id, text, from = new { is_bot = false }, chat = new { id = chatId, type = "group" } }
    };

    private static object ModelCalls(params (string Name, object Args)[] calls) => new
    {
        choices = new[] { new { finish_reason = "tool_calls", message = new { tool_calls = calls.Select(c =>
            new { function = new { name = c.Name, arguments = JsonSerializer.Serialize(c.Args) } }) } } }
    };

    private sealed class WorkerSetup : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
        private readonly HttpClient _http;
        public FakeHttp Handler { get; } = new();
        public string Path => System.IO.Path.Combine(_directory.FullName, "state.db");
        public WorkerSetup() => _http = new(Handler);
        public ShoppingListStore Open() => new(Path, _key, -77);
        public ShoppingWorker Worker(ShoppingListStore store, bool aiEnabled = true) => new(store, new(_http, "test", -77),
            new(_http, new ShoppingListConfig { BaseUrl = "https://model.invalid/api/v1/", ModelToken = "model-token" }), aiEnabled,
            TimeProvider.System, NullLogger.Instance);
        public void Dispose()
        {
            _http.Dispose();
            _directory.Delete(true);
        }
    }

    private sealed class FakeHttp : HttpMessageHandler
    {
        public Queue<object> Updates { get; } = new();
        public Queue<object> RepliesFromModel { get; } = new();
        public List<string> ModelRequests { get; } = [];
        public List<string> ModelPaths { get; } = [];
        public List<string> Receipts { get; } = [];
        public bool FailNextSend { get; set; }
        public int FileRequests { get; private set; }
        public byte[] Audio { get; } = [1, 2, 3];
        public bool DownloadFails { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            object result;
            if (request.RequestUri!.Host == "model.invalid")
            {
                (request.Headers.Authorization?.ToString()).Should().Be("Bearer model-token");
                ModelPaths.Add(request.RequestUri.AbsolutePath);
                ModelRequests.Add(await request.Content!.ReadAsStringAsync(ct));
                result = RepliesFromModel.Dequeue();
            }
            else if (request.RequestUri.AbsolutePath.EndsWith("/getUpdates", StringComparison.Ordinal))
            {
                object[] updates = Updates.TryDequeue(out var update) ? [update] : [];
                result = new { ok = true, result = updates };
            }
            else if (request.RequestUri.AbsolutePath == "/bottest/getFile")
            {
                FileRequests++;
                using var body = await request.Content!.ReadFromJsonAsync<JsonDocument>(ct);
                body!.RootElement.GetProperty("file_id").GetString().Should().Be("voice-file");
                result = new { ok = true, result = new { file_path = "voice/file.oga" } };
            }
            else if (request.RequestUri.AbsolutePath == "/file/bottest/voice/file.oga")
            {
                return new(DownloadFails ? HttpStatusCode.NotFound : HttpStatusCode.OK) { Content = new ByteArrayContent(Audio) };
            }
            else
            {
                if (FailNextSend)
                {
                    FailNextSend = false;
                    return new(HttpStatusCode.ServiceUnavailable);
                }
                using var body = await request.Content!.ReadFromJsonAsync<JsonDocument>(ct);
                body!.RootElement.GetProperty("chat_id").GetInt64().Should().Be(-77);
                Receipts.Add(body.RootElement.GetProperty("text").GetString()!);
                result = new { ok = true };
            }
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(result) };
        }
    }
}
