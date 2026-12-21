using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.ViewModels;
using Xunit;

namespace ChameLab.Tests;

public class NdefEditorTests
{
    /// <summary>A factory-fresh NTAG213 and an editor writing into it as the card editor does.</summary>
    private static (List<byte[]> Pages, NdefEditorViewModel Editor, Func<int> Writes) Ntag213()
    {
        var pages = Enumerable.Range(0, 45).Select(_ => new byte[4]).ToList();
        pages[0] = [0x04, 0x11, 0x22, 0xBF];
        pages[3] = [0xE1, 0x10, 0x12, 0x00];
        pages[4] = [0x03, 0x00, 0xFE, 0x00];
        pages[41] = [0x04, 0x00, 0x00, 0xFF];
        pages[43] = [0xFF, 0xFF, 0xFF, 0xFF];
        var writes = 0;
        NdefEditorViewModel? editor = null;
        editor = new NdefEditorViewModel(() => (pages, TagSpecificType.Ntag213), (area, cc) =>
        {
            writes++;
            if (cc is not null) pages[3] = cc;
            for (var i = 0; i < area.Length / 4; i++) pages[Type2Ndef.FirstPage + i] = area[(i * 4)..(i * 4 + 4)];
            // The memory reports the change back, as HexBuffer.Changed does.
            editor!.Refresh();
        });
        editor.Refresh();
        return (pages, editor, () => writes);
    }

    private static IReadOnlyList<NdefRecord> Message(List<byte[]> pages) =>
        Type2Ndef.Read(pages, TagSpecificType.Ntag213).Records ?? [];

    [Fact]
    public void ValidEditsGoStraightIntoTheMemory()
    {
        var (pages, editor, writes) = Ntag213();
        Assert.True(editor.CanEdit);
        editor.AddCommand.Execute(NdefRecordKind.Link);
        var link = Assert.Single(editor.Records);

        // A new link is not valid yet, so the memory keeps its (empty) message.
        Assert.Equal(0, writes());
        Assert.NotNull(link.Error);

        link.Uri = "https://example.com";
        Assert.Null(link.Error);
        var record = Assert.Single(Message(pages));
        Assert.True(Ndef.TryUri(record, out var uri));
        Assert.Equal("https://example.com", uri);
        // The editor's own write doesn't rebuild the list under the record being typed in.
        Assert.Same(link, Assert.Single(editor.Records));
        Assert.Equal(NdefRecordKind.Link, link.Kind);
    }

    [Fact]
    public void IncompleteNdefFieldsAreValidatedWithoutExceptions()
    {
        var (_, editor, writes) = Ntag213();
        var thread = Environment.CurrentManagedThreadId;
        var exceptions = 0;
        EventHandler<FirstChanceExceptionEventArgs> count = (_, e) =>
        {
            if (Environment.CurrentManagedThreadId == thread && e.Exception is FormatException or OverflowException) exceptions++;
        };
        AppDomain.CurrentDomain.FirstChanceException += count;
        try
        {
            editor.AddCommand.Execute(NdefRecordKind.Raw);
            var record = Assert.Single(editor.Records);
            record.RawTnf = NdefTnf.Unknown;
            var before = writes();
            record.RawPayload = "A";
            Assert.NotNull(record.Error);
            Assert.Equal(before, writes());
            record.RawPayload = "AB";
            Assert.Null(record.Error);
            Assert.True(writes() > before);
        }
        finally { AppDomain.CurrentDomain.FirstChanceException -= count; }
        Assert.Equal(0, exceptions);
    }

    [Fact]
    public void DraggingAndRemovingRewriteTheMessage()
    {
        var (pages, editor, _) = Ntag213();
        editor.AddCommand.Execute(NdefRecordKind.Text);
        editor.Records[0].Text = "first";
        editor.AddCommand.Execute(NdefRecordKind.Text);
        editor.Records[1].Text = "second";
        Assert.Equal(2, Message(pages).Count);

        editor.MoveItem(1, 0);
        editor.CommitOrder();
        Assert.True(Ndef.TryText(Message(pages)[0], out var text, out _));
        Assert.Equal("second", text);

        editor.RemoveCommand.Execute(editor.Records[0]);
        Assert.True(Ndef.TryText(Assert.Single(Message(pages)), out text, out _));
        Assert.Equal("first", text);
    }

    [Fact]
    public void BytesAreCountedAndTooManyStayOutOfTheMemory()
    {
        var (pages, editor, writes) = Ntag213();
        editor.AddCommand.Execute(NdefRecordKind.Text);
        editor.Records[0].Text = "hi";
        // TLV header (2) + record (3 header + "T" + status + "en" + "hi" = 9) + terminator (1).
        Assert.Equal("12 of 144 bytes · 132 left", editor.Usage);
        Assert.False(editor.IsOverCapacity);
        var written = writes();

        editor.Records[0].Text = new string('x', 200);
        Assert.True(editor.IsOverCapacity);
        Assert.EndsWith("over", editor.Usage);
        Assert.Equal(written, writes());
        Assert.True(Ndef.TryText(Assert.Single(Message(pages)), out var text, out _));
        Assert.Equal("hi", text);
    }

    [Fact]
    public void PhoneEmailSmsAndPlacesComeBackAsTheirOwnKinds()
    {
        var (_, editor, _) = Ntag213();
        editor.AddCommand.Execute(NdefRecordKind.Phone);
        editor.Records[0].Phone = "+1 555 0100";
        editor.AddCommand.Execute(NdefRecordKind.Email);
        editor.Records[1].Email = "me@example.com";
        editor.Records[1].Subject = "Hello";
        editor.AddCommand.Execute(NdefRecordKind.Sms);
        editor.Records[2].Phone = "+15550100";
        editor.Records[2].Message = "Hi";
        editor.AddCommand.Execute(NdefRecordKind.Geo);
        editor.Records[3].Latitude = "48.8584";
        editor.Records[3].Longitude = "2.2945";
        Assert.All(editor.Records, r => Assert.Null(r.Error));

        editor.Refresh();
        Assert.Equal([NdefRecordKind.Phone, NdefRecordKind.Email, NdefRecordKind.Sms, NdefRecordKind.Geo],
            editor.Records.Select(r => r.Kind));
        Assert.Equal("+15550100", editor.Records[0].Phone);
        Assert.Equal("Hello", editor.Records[1].Subject);
        Assert.Equal("Hi", editor.Records[2].Message);
        Assert.Equal("2.2945", editor.Records[3].Longitude);
    }

    [Fact]
    public void AContactComesBackAsAContact()
    {
        var (_, editor, _) = Ntag213();
        editor.AddCommand.Execute(NdefRecordKind.Contact);
        Assert.NotNull(editor.Records[0].Error); // a contact needs a name
        editor.Records[0].Name = "Ann Lee";
        editor.Records[0].Phone = "+15550100";
        Assert.Null(editor.Records[0].Error);

        editor.Refresh();
        var contact = Assert.Single(editor.Records);
        Assert.Equal(NdefRecordKind.Contact, contact.Kind);
        Assert.Equal("Ann Lee", contact.Name);
        Assert.Equal("+15550100", contact.Phone);
    }

    [Fact]
    public void AChangeMadeElsewhereReloadsTheList()
    {
        var (_, editor, _) = Ntag213();
        editor.AddCommand.Execute(NdefRecordKind.Text);
        editor.Records[0].Text = "typed";
        var before = editor.Records[0];

        // E.g. the hex editor: the memory changes, and the list is read from it again.
        editor.Refresh();
        Assert.NotSame(before, Assert.Single(editor.Records));
        Assert.Equal("typed", editor.Records[0].Text);
        Assert.Equal(NdefRecordKind.Text, editor.Records[0].Kind);
    }

    [Fact]
    public void UnrelatedPageEditKeepsNdefRecordEditors()
    {
        var (pages, editor, _) = Ntag213();
        editor.AddCommand.Execute(NdefRecordKind.Text);
        editor.Records[0].Text = "typed";
        var record = Assert.Single(editor.Records);
        pages[0][1] = 0xAB;
        editor.Refresh(preserveUnchanged: true);
        Assert.Same(record, Assert.Single(editor.Records));
    }
}
