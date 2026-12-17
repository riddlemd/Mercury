using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class AttachmentsTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13];

    // The stored row of a sent message with a text file and an image, as the live gateway wrote it (paths neutral).
    private const string StoredRow = """
        @file:.hermes/attachments/notes.txt

        What colour, and what word?

        --- Attached Context ---

        📄 @file:.hermes/attachments/notes.txt (8 tokens)
        ```
        The secret word is TANGERINE.
        ```

        [Image attached at: /home/u/.hermes/cache/documents/native-inputs/ab12/upload_x.png]
        [screenshot]
        """;

    private static string Shape(IEnumerable<MessageAttachment> items) => string.Join(", ", items.Select(a => $"{a.Kind}:{a.Name}"));

    [Fact]
    public void Given_a_stored_turn_with_a_file_and_an_image_When_split_Then_only_the_typed_words_remain_beside_both_attachments()
    {
        // Given / When
        var (text, attachments) = Attachments.Split(StoredRow.ReplaceLineEndings("\n"));

        // Then
        Assert.Equal("What colour, and what word?", text);
        Assert.Equal("File:notes.txt, Image:upload_x.png", Shape(attachments));
        Assert.Equal("/home/u/.hermes/cache/documents/native-inputs/ab12/upload_x.png", attachments[1].Path);
    }

    [Fact]
    public void Given_a_caption_that_only_quotes_the_hint_format_When_split_Then_the_text_is_left_alone()
    {
        // Given: two hint lines but one placeholder, so it isn't the gateway's suffix
        var text = "Look:\n\n[Image attached at: /a.png]\n[Image attached at: /b.png]\n[screenshot]";

        // When
        var (typed, attachments) = Attachments.Split(text);

        // Then
        Assert.Equal(text, typed);
        Assert.Empty(attachments);
    }

    [Fact]
    public void Given_plain_text_When_split_Then_it_comes_back_unchanged()
    {
        // Given
        var text = "  hello\n@file:not-a-leading-ref because prose follows ";

        // When / Then
        Assert.Same(text, Attachments.Split(text).Text);
        Assert.Empty(Attachments.Split(text).Attachments);
    }

    [Fact]
    public void Given_clip_hints_and_a_video_frame_group_When_split_Then_the_clips_lift_out_and_the_default_caption_goes()
    {
        // Given
        var text = "What's in this attachment?\n[Audio attached at: /c/voice.ogg | 0:04]\n[Video attached at: /c/clip.mp4]\n[Video frames from clip.mp4]\n[screenshot]\n[screenshot detail=low]\n[audio omitted: not kept in saved history]";

        // When
        var (typed, attachments) = Attachments.Split(text);

        // Then
        Assert.Equal("", typed);
        Assert.Equal("Audio:voice.ogg, Video:clip.mp4", Shape(attachments));
    }

    [Fact]
    public void Given_a_typed_message_with_a_clip_When_split_Then_the_words_stay()
    {
        // Given
        var text = "Transcribe this\n[The user attached an audio file at: /c/memo.m4a]";

        // When
        var (typed, attachments) = Attachments.Split(text);

        // Then
        Assert.Equal(("Transcribe this", "Audio:memo.m4a"), (typed, Shape(attachments)));
    }

    [Fact]
    public void Given_an_image_only_turn_When_split_Then_the_gateways_caption_is_not_shown_as_typed()
    {
        // Given
        var text = "What do you see in this image?\n\n[Image attached at: /i/a.png]\n[screenshot]";

        // When / Then
        Assert.Equal(("", "Image:a.png"), (Attachments.Split(text).Text, Shape(Attachments.Split(text).Attachments)));
    }

    [Fact]
    public void Given_leading_refs_of_each_kind_When_split_Then_each_becomes_its_chip()
    {
        // Given
        var text = "@file:\"My Notes/plan v2.md\"\n@url:https://example.com/a\n@folder:src/app/\n@file:sounds/beep.mp3\n@image:/p/shot.png\n\nRead these";

        // When
        var (typed, attachments) = Attachments.Split(text);

        // Then
        Assert.Equal("Read these", typed);
        Assert.Equal("File:plan v2.md, Url:https://example.com/a, Folder:app, Audio:beep.mp3, Image:shot.png", Shape(attachments));
        Assert.Equal("My Notes/plan v2.md", attachments[0].Path);
    }

    [Fact]
    public void Given_context_only_an_older_gateway_kept_When_split_Then_the_ref_is_hoisted_and_warnings_dropped()
    {
        // Given: the prose lost its ref; the attached context still names it
        var text = "Summarise\n\n--- Attached Context ---\n\n📄 @file:docs/a.txt (3 tokens)\n```\nabc\n```";
        var warned = "Hi there\n\n--- Context Warnings ---\n- @file:x: file not found";

        // When
        var (typed, attachments) = Attachments.Split(text);
        var (plain, none) = Attachments.Split(warned);

        // Then
        Assert.Equal(("Summarise", "File:a.txt"), (typed, Shape(attachments)));
        Assert.Equal(("Hi there", 0), (plain, none.Count));
    }

    [Theory]
    [InlineData("hi", "hi")]
    [InlineData("", "@file:a.txt")]
    [InlineData("hi", "@file:a.txt\n@file:b.txt\n\nhi")]
    public void Given_refs_and_typed_text_When_composed_Then_refs_lead_and_a_blank_line_separates(string typed, string expected)
    {
        // Given
        var refs = expected.StartsWith('@') ? expected.Split("\n\n")[0].Split('\n') : [];

        // When / Then
        Assert.Equal(expected, Attachments.ComposeText(typed, refs, [AttachmentKind.File]));
    }

    [Fact]
    public void Given_media_and_nothing_typed_When_composed_Then_the_reference_clients_caption_is_sent()
    {
        // Given / When / Then
        Assert.Equal(Attachments.ImageCaption, Attachments.ComposeText("", [], [AttachmentKind.Image]));
        Assert.Equal(Attachments.ClipCaption, Attachments.ComposeText("", [], [AttachmentKind.Image, AttachmentKind.Video]));
        Assert.Equal("", Attachments.ComposeText("", [], [AttachmentKind.File]));
    }

    [Fact]
    public void Given_bytes_When_made_into_an_attachment_Then_images_are_known_by_their_bytes_and_clips_by_their_name()
    {
        // Given / When
        var (png, _) = Attachments.FromBytes("shot.dat", Png);
        var (fake, _) = Attachments.FromBytes("fake.png", "not an image"u8.ToArray());
        var (song, _) = Attachments.FromBytes("song.mp3", [1, 2, 3]);
        var (paste, _) = Attachments.FromBytes("", "text"u8.ToArray());

        // Then
        Assert.Equal((AttachmentKind.Image, "image/png", true), (png!.Kind, png.Mime, png.PreviewUrl!.StartsWith("data:image/png;base64,", StringComparison.Ordinal)));
        Assert.Equal((AttachmentKind.File, true), (fake!.Kind, fake.PreviewUrl is null));
        Assert.Equal((AttachmentKind.Audio, "audio/mpeg", true), (song!.Kind, song.Mime, song.IsMedia));
        Assert.Equal(("attachment", false), (paste!.Name, paste.IsMedia));
    }

    [Fact]
    public void Given_an_image_at_and_over_the_gateways_limit_When_made_Then_only_the_larger_is_refused_and_big_ones_get_no_preview()
    {
        // Given
        var atLimit = new byte[Attachments.MaxImageBytes];
        Png.CopyTo(atLimit, 0);
        var over = new byte[Attachments.MaxImageBytes + 1];
        Png.CopyTo(over, 0);
        var big = new byte[Attachments.MaxPreviewBytes + 1];
        Png.CopyTo(big, 0);

        // When
        var (ok, okProblem) = Attachments.FromBytes("a.png", atLimit);
        var (_, overProblem) = Attachments.FromBytes("b.png", over);
        var (noPreview, _) = Attachments.FromBytes("c.png", big);

        // Then
        Assert.Equal((true, (string?)null), (ok is not null, okProblem));
        Assert.Equal("b.png is too large (25 MB; the limit is 25 MB).", overProblem);
        Assert.Null(noPreview!.PreviewUrl);
    }

    [Fact]
    public void Given_a_clip_over_its_limit_When_made_Then_it_is_refused()
    {
        // Given
        var over = new byte[Attachments.MaxClipBytes + 1];

        // When / Then
        Assert.Contains("the limit is 64 MB", Attachments.FromBytes("v.mp4", over).Problem);
    }

    [Fact]
    public async Task Given_picked_files_When_made_Then_images_carry_bytes_other_files_only_their_path()
    {
        // Given
        var dir = Directory.CreateTempSubdirectory("mercury-attach");
        var text = Path.Combine(dir.FullName, "notes.txt");
        var image = Path.Combine(dir.FullName, "pic.png");
        var song = Path.Combine(dir.FullName, "song.mp3");
        await File.WriteAllTextAsync(text, "hello");
        await File.WriteAllBytesAsync(image, Png);
        await File.WriteAllBytesAsync(song, [1, 2, 3]);

        try
        {
            // When
            var (file, _) = await Attachments.FromFileAsync(text);
            var (pic, _) = await Attachments.FromFileAsync(image);
            var (clip, _) = await Attachments.FromFileAsync(song);
            var (_, missing) = await Attachments.FromFileAsync(Path.Combine(dir.FullName, "gone.txt"));

            // Then
            Assert.Equal((AttachmentKind.File, 5L, true, text), (file!.Kind, file.Size, file.Bytes is null, file.LocalPath));
            Assert.Equal((AttachmentKind.Image, Png.Length, image), (pic!.Kind, pic.Bytes!.Length, pic.LocalPath));
            Assert.Equal((AttachmentKind.Audio, 3), (clip!.Kind, clip.Bytes!.Length));
            Assert.Equal("gone.txt no longer exists.", missing);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void Given_a_queue_entry_with_files_When_read_Then_the_strip_shows_words_or_names_and_keeps_the_files()
    {
        // Given
        var words = new JsonObject { ["admission_id"] = "a1", ["text"] = "@file:x/report.pdf\n\nRead it", ["status"] = "queued" };
        var bare = new JsonObject { ["admission_id"] = "a2", ["text"] = "@file:x/report.pdf", ["status"] = "queued" };

        // When
        var first = QueuedPrompt.FromPending(words)!.Value.Prompt;
        var second = QueuedPrompt.FromPending(bare)!.Value.Prompt;

        // Then
        Assert.Equal(("Read it", "File:report.pdf"), (first.Text, Shape(first.Files!)));
        Assert.Equal("report.pdf", second.Text);
    }

    [Fact]
    public void Given_a_stored_user_row_When_the_transcript_is_built_Then_its_bubble_carries_the_attachments()
    {
        // Given
        var rows = new JsonArray { new JsonObject { ["role"] = "user", ["text"] = StoredRow.ReplaceLineEndings("\n"), ["row_id"] = 4 } };

        // When
        var user = TranscriptBuilder.Build(rows).Single();

        // Then
        Assert.Equal(("What colour, and what word?", "File:notes.txt, Image:upload_x.png"), (user.PlainText, Shape(user.Attachments)));
    }
}

public class AttachmentSendTests
{
    private static long s_seq = 900;

    private static GatewayEvent Ev(string type, string payload) =>
        new(type, "s1", JsonNode.Parse(payload), new JsonObject { ["seq"] = Interlocked.Increment(ref s_seq), ["session_id"] = "s1", ["type"] = type });

    private static async Task<(FakeRpc Rpc, ChatSession Session)> OpenAsync(bool local = true, string busy = "interrupt")
    {
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot();
        rpc.Answers["session.transcript"] = _ => FakeRpc.Page(null, "q1", "a1");
        rpc.Answers["config.get"] = _ => new JsonObject { ["key"] = "busy", ["value"] = busy };
        rpc.Answers["image.attach_bytes"] = p => new JsonObject { ["attached"] = true, ["path"] = "/cache/" + p["filename"], ["mime"] = "image/png" };
        rpc.Answers["media.attach_bytes"] = p => new JsonObject { ["attached"] = true, ["path"] = "/cache/" + p["filename"], ["mime"] = "audio/mpeg" };
        rpc.Answers["file.attach"] = p => new JsonObject { ["attached"] = true, ["ref_text"] = "@file:" + (p["path"]?.ToString() ?? "attachments/" + p["name"]) };
        rpc.Answers["prompt.submit"] = _ => new JsonObject { ["admission_id"] = "a1", ["status"] = "started" };
        var session = new ChatSession(rpc, "default", "s1", true) { GatewayReadsLocalFiles = local };
        await session.OpenAsync();
        await session.RefreshBusyModeAsync();
        return (rpc, session);
    }

    private static ComposerAttachment Image(string name = "a.png") =>
        Attachments.FromBytes(name, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]).Attachment!;

    private static ComposerAttachment Picked(string path) => new()
    {
        Id = Guid.NewGuid().ToString("N"), Kind = AttachmentKind.File, Name = Path.GetFileName(path), Mime = "text/plain", Size = 2, LocalPath = path,
    };

    [Fact]
    public async Task Given_an_image_and_a_picked_file_When_sent_Then_the_image_rides_attachments_and_the_file_leads_the_text()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.AddAttachment(Image());
        session.AddAttachment(Picked("/home/x/doc.txt"));

        // When
        await session.SendAsync("Look at these");

        // Then
        var submit = rpc.Last("prompt.submit");
        Assert.Equal("@file:/home/x/doc.txt\n\nLook at these", submit["text"]!.ToString());
        Assert.Equal("""[{"path":"/cache/a.png","mime":"image/png"}]""", submit["attachments"]!.ToJsonString());
        Assert.Equal("/home/x/doc.txt", rpc.Last("file.attach")["path"]!.ToString());
        Assert.Equal("a.png", rpc.Last("image.attach_bytes")["filename"]!.ToString());
        Assert.Empty(session.DraftAttachments);
        Assert.Equal(["Image:a.png", "File:doc.txt"], session.Messages[^1].Attachments.Select(a => $"{a.Kind}:{a.Name}"));
    }

    [Fact]
    public async Task Given_a_remote_gateway_When_a_picked_file_is_sent_Then_its_bytes_go_not_its_path()
    {
        // Given
        var dir = Directory.CreateTempSubdirectory("mercury-attach");
        var path = Path.Combine(dir.FullName, "doc.txt");
        await File.WriteAllTextAsync(path, "hi");
        var (rpc, session) = await OpenAsync(local: false);
        session.AddAttachment(Picked(path));

        try
        {
            // When
            await session.SendAsync("");

            // Then
            var attach = rpc.Last("file.attach");
            Assert.Equal(("doc.txt", "data:text/plain;base64,aGk=", false), (attach["name"]!.ToString(), attach["data_url"]!.ToString(), attach.ContainsKey("path")));
            Assert.Equal("@file:attachments/doc.txt", rpc.Last("prompt.submit")["text"]!.ToString());
            Assert.False(rpc.Last("prompt.submit").ContainsKey("attachments"));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task Given_the_gateway_may_not_open_the_path_When_sent_Then_the_bytes_go_instead()
    {
        // Given
        var dir = Directory.CreateTempSubdirectory("mercury-attach");
        var path = Path.Combine(dir.FullName, "private.txt");
        await File.WriteAllTextAsync(path, "hi");
        var (rpc, session) = await OpenAsync();
        rpc.Answers["file.attach"] = p => p.ContainsKey("path")
            ? throw new GatewayRpcException("file.attach", 4003, "permission_denied")
            : new JsonObject { ["ref_text"] = "@file:attachments/private.txt" };
        session.AddAttachment(Picked(path));

        try
        {
            // When
            await session.SendAsync("read");

            // Then
            Assert.Equal(2, rpc.Calls.Count(c => c.Method == "file.attach"));
            Assert.Equal("@file:attachments/private.txt\n\nread", rpc.Last("prompt.submit")["text"]!.ToString());
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task Given_staging_fails_When_sent_Then_nothing_is_submitted_and_the_files_return_to_the_composer()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Failures["image.attach_bytes"] = new GatewayRpcException("image.attach_bytes", null, "invalid_params");
        var image = Image();
        session.AddAttachment(image);

        // When
        await session.SendAsync("see");

        // Then
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "prompt.submit");
        Assert.Equal([image.Id], session.DraftAttachments.Select(a => a.Id));
        Assert.Equal("Couldn't attach a.png: image.attach_bytes: invalid_params", session.Messages[^1].Error);
    }

    [Fact]
    public async Task Given_a_turn_running_under_interrupt_When_files_are_sent_Then_they_queue_and_never_redirect()
    {
        // Given
        var (rpc, session) = await OpenAsync(busy: "interrupt");
        session.HandleEvent(Ev("message.start", """{"turn_id":"t1"}"""));
        rpc.Answers["prompt.submit"] = _ => new JsonObject { ["admission_id"] = "q1", ["status"] = "queued" };
        session.AddAttachment(Image("shot.png"));

        // When
        await session.SendAsync("");

        // Then
        Assert.DoesNotContain(rpc.Calls, c => c.Method is "session.redirect" or "session.steer");
        Assert.Equal("What do you see in this image?", rpc.Last("prompt.submit")["text"]!.ToString());
        Assert.Equal(["shot.png"], session.Queued.Select(q => q.Text));
    }

    [Fact]
    public async Task Given_a_queued_message_with_files_When_its_turn_starts_Then_its_bubble_shows_the_files_sent()
    {
        // Given
        var (rpc, session) = await OpenAsync(busy: "queue");
        session.HandleEvent(Ev("message.start", """{"turn_id":"t1"}"""));
        rpc.Answers["prompt.submit"] = _ => new JsonObject { ["admission_id"] = "q1", ["status"] = "queued" };
        session.AddAttachment(Image("shot.png"));
        await session.SendAsync("this one");

        // When
        session.HandleEvent(Ev("message.complete", """{"text":"done","status":"complete"}"""));
        session.HandleEvent(Ev("session.info", new JsonObject
        {
            ["running"] = true,
            ["pending"] = new JsonArray { new JsonObject { ["admission_id"] = "q1", ["text"] = "this one", ["status"] = "started" } },
        }.ToJsonString()));

        // Then
        var bubble = session.Messages.Single(m => m.Role == ChatRole.User && m.PlainText == "this one");
        Assert.Equal(["shot.png"], bubble.Attachments.Select(a => a.Name));
        Assert.NotNull(bubble.Attachments[0].PreviewUrl);
    }

    [Fact]
    public async Task Given_ten_images_waiting_When_another_media_file_is_added_Then_it_is_refused_but_a_document_still_fits()
    {
        // Given
        var (_, session) = await OpenAsync();
        for (var i = 0; i < Attachments.MaxMedia; i++) Assert.Null(session.AddAttachment(Image($"{i}.png")));

        // When
        var refused = session.AddAttachment(Image("11.png"));
        var accepted = session.AddAttachment(Picked("/x/a.txt"));

        // Then
        Assert.Equal("A message can carry up to 10 images and clips.", refused);
        Assert.Null(accepted);
        Assert.Equal(11, session.DraftAttachments.Count);
    }

    [Fact]
    public async Task Given_files_waiting_When_a_slash_command_is_run_Then_it_is_refused_and_the_files_stay()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.AddAttachment(Image());

        // When
        await session.RunCommandAsync("/usage");

        // Then
        Assert.Equal("/usage can't take attachments. Remove them first, or send them as a message.", session.Error);
        Assert.Single(session.DraftAttachments);
        Assert.DoesNotContain(rpc.Calls, c => c.Method is "prompt.submit" or "slash.exec" or "command.dispatch");
    }

    [Fact]
    public async Task Given_a_removed_chip_When_sent_Then_it_does_not_go()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        var keep = Image("keep.png");
        var drop = Image("drop.png");
        session.AddAttachment(keep);
        session.AddAttachment(drop);

        // When
        session.RemoveAttachment(drop.Id);
        await session.SendAsync("one");

        // Then
        Assert.Equal(["keep.png"], rpc.Calls.Where(c => c.Method == "image.attach_bytes").Select(c => c.Params["filename"]!.ToString()));
    }
}
