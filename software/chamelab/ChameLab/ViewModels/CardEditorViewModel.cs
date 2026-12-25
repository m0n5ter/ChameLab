using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows.Input;
using ChameLab.Controls;
using ChameLab.Models;
using ChameLab.Protocol;
using ReactiveUI;
using ChameLab.Localization;

namespace ChameLab.ViewModels;

/// <summary>
/// Editable working copy of a card: name, color, identity and memory. Used
/// both for a card being added and for a saved card; <see cref="IsDirty"/>
/// tells whether anything differs from what the editor was opened with.
/// </summary>
public sealed class CardEditorViewModel : ViewModelBase, IProtectionSettings
{
    private CardSave _source;
    private MifareCardInfo? _mifareInfo;
    private string _baseline = string.Empty;
    private string _name;
    private string _color;
    private TagSpecificType _tag;
    private string _uid;
    private string _sak;
    private string _atqa;
    private string _ats;
    private List<byte[]> _data;
    private HexBuffer? _memory;

    // Blank-card memory for the current type and identity: shown in place of unread rows, never saved.
    private List<byte[]>? _template;
    private int _templateUidLength;
    // Memory of another layout set aside by a type change; restored when switching back.
    private (TagSpecificType Tag, List<byte[]> Data)? _stash;
    // A card entered by hand: its memory is a blank card's, all of it known rather than unread.
    private readonly bool _blankMemory;
    // The blank memory last laid down; rows still holding it follow identity edits (block 0, UID pages).
    private List<byte[]>? _blank;

    /// <param name="restrictType">
    /// A saved card: offer only the tag types its data stays valid for (see
    /// <see cref="CardTags.CompatibleTypes"/>); a card without a type still gets them all.
    /// </param>
    /// <param name="sameFrequency">
    /// A scanned tag: offer only types of its frequency (no MIFARE for an LF scan, no EM410x for HF).
    /// </param>
    /// <param name="blankMemory">
    /// A card entered by hand: memory it lacks is filled with a factory-blank card's, which is saved with it.
    /// </param>
    public CardEditorViewModel(CardSave source, bool restrictType = false, bool sameFrequency = false,
        bool blankMemory = false, bool deferParse = false)
    {
        _source = source;
        _mifareInfo = source.Tag.IsMifareClassic() ? source.Extra.MifareInfo : null;
        _blankMemory = blankMemory;
        IsTypeRestricted = restrictType && source.Tag != TagSpecificType.Undefined;
        TagChoices = IsTypeRestricted ? source.Tag.CompatibleTypes()
            : sameFrequency && source.Tag != TagSpecificType.Undefined
                ? AllTagTypes.Where(t => t.SenseType() == source.Tag.SenseType()).ToArray()
                : AllTagTypes;
        _name = source.Name;
        _color = source.Color;
        _tag = source.Tag == TagSpecificType.Undefined ? TagSpecificType.Mifare1024 : source.Tag;
        _uid = Hex.Spaced(source.Uid);
        _sak = source.Sak.ToString("X2");
        _atqa = Hex.Spaced(SwapAtqa(source.Atqa));
        _ats = Hex.Spaced(source.Ats);
        _data = source.Data.Select(d => (byte[])d.Clone()).ToList();
        Ndef = new NdefEditorViewModel(() => (_data, _tag), WriteNdef);
        RebuildRows();
        _baseline = Fingerprint();
        if (!deferParse) ParserResults.ScheduleParse(Draft());
        ClearSectorCommand = ReactiveCommand.Create(() =>
        {
            if (_tag.IsMifareClassic())
                Memory?.ClearRows(MifareClassic.SectorFirstBlock(_selectedSector), MifareClassic.BlocksInSector(_selectedSector));
            else
                SelectedMemory?.ClearRows(0, SelectedMemory.RowCount);
        });
        UseDefaultSectorAccessBitsCommand = ReactiveCommand.Create(UseDefaultSectorAccessBits);
        GenerateUidCommand = ReactiveCommand.Create(GenerateUid);
    }

    internal const string ParserResultsExpandedSetting = "cardsParserResultsExpanded";

    public string Id => _source.Id;
    public CardParserResultsViewModel ParserResults { get; } = new(ParserResultsExpandedSetting);

    public sealed record DesfireFileDisplayItem(string Header, string StatusText, string DetailText);
    public sealed record DesfireAppDisplayItem(string Header, string StatusText, IReadOnlyList<DesfireFileDisplayItem> Files);

    public DesfireSnapshot? DesfireSnapshot => _source.Extra.Desfire;
    public bool HasDesfireSnapshot => _source.Extra.Desfire is not null;
    public bool CanReadDesfire => _tag == TagSpecificType.Hf14a4;
    public bool ShowDesfireSection => CanReadDesfire || HasDesfireSnapshot;
    public bool DesfireIsPartial => _source.Extra.Desfire?.IsPartial == true;
    public string DesfireSummaryText => _source.Extra.Desfire is { } d
        ? string.Format(Strings.Cards_DesfireSummary, d.Version.VariantName, d.Applications.Count, d.ReadableFiles, d.TotalFiles)
        : string.Empty;
    public IReadOnlyList<DesfireAppDisplayItem> DesfireApplications => BuildDesfireDisplay(_source.Extra.Desfire);

    private static IReadOnlyList<DesfireAppDisplayItem> BuildDesfireDisplay(DesfireSnapshot? snap)
    {
        if (snap is null || snap.Applications.Count == 0) return [];
        var list = new List<DesfireAppDisplayItem>(snap.Applications.Count);
        foreach (var app in snap.Applications)
        {
            var ks = app.KeySettings.HasValue && app.MaxKeys.HasValue
                ? $" (keys {app.KeySettings.Value:X2} {app.MaxKeys.Value:X2})"
                : string.Empty;
            var files = new List<DesfireFileDisplayItem>(app.Files.Count);
            foreach (var f in app.Files)
            {
                var detail = f.FileType switch
                {
                    DesfireFileType.Value when f.Value.HasValue => $"Value: {f.Value.Value}",
                    DesfireFileType.LinearRecord or DesfireFileType.CyclicRecord when f.Records.Count > 0 =>
                        $"{f.Records.Count} record(s) x {f.Size} B - {PreviewHex(f.Records[0])}",
                    _ when f.Data.Length > 0 => $"{f.Data.Length} B - {PreviewHex(f.Data)}",
                    _ => $"{f.Size} B",
                };
                files.Add(new DesfireFileDisplayItem(
                    $"0x{f.FileId:X2} ({f.FileType}, {f.CommMode}, AR {f.AccessRights:X4})",
                    f.Status.ToString(),
                    detail));
            }
            list.Add(new DesfireAppDisplayItem($"AID {app.Aid}{ks}", app.FileListStatus.ToString(), files));
        }
        return list;
    }

    private static string PreviewHex(byte[] bytes)
    {
        var take = Math.Min(bytes.Length, 24);
        var hex = Convert.ToHexString(bytes.AsSpan(0, take));
        return bytes.Length > take ? hex + "…" : hex;
    }

    private void RaiseDesfireProperties()
    {
        this.RaisePropertyChanged(nameof(DesfireSnapshot));
        this.RaisePropertyChanged(nameof(HasDesfireSnapshot));
        this.RaisePropertyChanged(nameof(CanReadDesfire));
        this.RaisePropertyChanged(nameof(ShowDesfireSection));
        this.RaisePropertyChanged(nameof(DesfireIsPartial));
        this.RaisePropertyChanged(nameof(DesfireSummaryText));
        this.RaisePropertyChanged(nameof(DesfireApplications));
    }

    // SEOS is left out: a slot needs its data and keys, which only the CLI (hf seos eload/keys) uploads.
    private static readonly IReadOnlyList<TagSpecificType> AllTagTypes =
        TagTypeExtensions.All().Where(t => t is not (TagSpecificType.Undefined or TagSpecificType.Seos)).ToArray();

    /// <summary>Tag types offered in the type picker.</summary>
    public IReadOnlyList<TagSpecificType> TagChoices { get; }

    /// <summary>The picker is narrowed to types compatible with the saved card.</summary>
    public bool IsTypeRestricted { get; }

    public bool CanChangeTag => TagChoices.Count > 1;

    /// <summary>Preset accents (ChameleonUltraGUI color picker defaults).</summary>
    public static IReadOnlyList<string> Palette => SlotColors.Palette;

    public string Name { get => _name; set { if (_name == value) return; this.RaiseAndSetIfChanged(ref _name, value); Touch(); } }
    public string Color
    {
        get => _color;
        set
        {
            // The swatch list deselects (and writes null) when the card's color isn't in the palette.
            if (string.IsNullOrWhiteSpace(value) || _color == value) return;
            this.RaiseAndSetIfChanged(ref _color, value);
            Touch();
        }
    }

    public TagSpecificType Tag
    {
        get => _tag;
        set
        {
            if (value == _tag) return;
            SetMifareInfo(null);
            var old = _tag;
            AdaptIdentity(old, value);
            if (old.IsMifareClassic() && value.IsMifareClassic()) ResizeMifareClassic(value.MifareClassicBlocks());
            else AdaptMemory(old, value);
            if (_blank is not null) _blank = BlankRows(value);
            SetTag(value);
        }
    }

    private void SetTag(TagSpecificType value)
    {
        // Named explicitly: inside SetTag the caller name would announce "SetTag" instead of Tag.
        this.RaiseAndSetIfChanged(ref _tag, value, nameof(Tag));
        this.RaisePropertyChanged(nameof(IsHf));
        this.RaisePropertyChanged(nameof(UidLabel));
        this.RaisePropertyChanged(nameof(UidHint));
        this.RaisePropertyChanged(nameof(UidLengths));
        this.RaisePropertyChanged(nameof(CanGenerateUid));
        this.RaisePropertyChanged(nameof(IsMifareClassic));
        this.RaisePropertyChanged(nameof(IsUltralight));
        this.RaisePropertyChanged(nameof(HasUltralightConfig));
        this.RaisePropertyChanged(nameof(UltralightKeyLegend));
        this.RaisePropertyChanged(nameof(HasPasswordConfig));
        this.RaisePropertyChanged(nameof(LfFields));
        this.RaisePropertyChanged(nameof(HasLfFields));
        RaiseDesfireProperties();
        this.RaisePropertyChanged(nameof(HasLfFacilityFields));
        this.RaisePropertyChanged(nameof(LfFacilityFormatHint));
        RaiseLfFacilityFields();
        RebuildRows();
        Touch();
    }

    /// <summary>Applies measured geometry while keeping the card's actual SAK and ATQA.</summary>
    internal void ApplyDetectedMifareType(MifareClassicType type)
    {
        var tag = MifareClassic.ToSlotTagType(type);
        if (!_tag.IsMifareClassic() || _tag == tag) return;
        ResizeMifareClassic(tag.MifareClassicBlocks());
        SetTag(tag);
    }

    public MifareCardInfo? MifareInfo => _mifareInfo;

    internal void SetMifareInfo(MifareCardInfo? info)
    {
        if (_mifareInfo == info) return;
        this.RaiseAndSetIfChanged(ref _mifareInfo, info, nameof(MifareInfo));
        Touch();
    }

    /// <summary>
    /// Switches SAK / ATQA to the new type's usual values when they are still the old
    /// type's (or ATQA was never set), so e.g. 1K → 4K also turns 08 / 00 04 into 18 / 00 02.
    /// </summary>
    private void AdaptIdentity(TagSpecificType from, TagSpecificType to)
    {
        var uid7 = _uid.Count(Uri.IsHexDigit) > 8;
        if (to.DefaultSakAtqa(uid7) is not { } next) return;
        var untouched = !Hex.TryParse(_atqa, out var atqa) || atqa.Length == 0
                                                           || (from.DefaultSakAtqa(uid7) is { } prev && Hex.TryParse(_sak, out var sak)
                                                                                                     && sak.SequenceEqual(new[] { prev.Sak }) && atqa.SequenceEqual(SwapAtqa(prev.Atqa)));
        if (!untouched) return;
        Sak = next.Sak.ToString("X2");
        Atqa = Hex.Spaced(SwapAtqa(next.Atqa));
    }

    /// <summary>
    /// Fits the dump to a MIFARE Classic size: a bigger card gets unread sectors, a smaller one
    /// sheds trailing sectors that hold nothing (blank or unread). Sectors with data stay until
    /// the card is saved, so switching back loses nothing; <see cref="MemoryWarning"/> says so.
    /// </summary>
    private void ResizeMifareClassic(int blocks)
    {
        if (_data.Count == 0) return;
        for (var b = _data.Count; b < blocks; b++) _data.Add(_blankMemory ? MifareClassic.BlankBlock(b) : []);
        while (_data.Count > blocks)
        {
            var first = MifareClassic.SectorFirstBlock(MifareClassic.SectorOfBlock(_data.Count - 1));
            if (first < blocks) break;
            var empty = Enumerable.Range(first, _data.Count - first)
                .All(b => _data[b].Length == 0 || MifareClassic.IsBlankBlock(b, _data[b]));
            if (!empty) break;
            _data.RemoveRange(first, _data.Count - first);
        }
    }

    /// <summary>
    /// Memory laid out for another type can't carry over: it is set aside (and comes back if
    /// the type is switched back before saving) and unread memory of the new type takes its
    /// place. A card with no memory stays identity only.
    /// </summary>
    private void AdaptMemory(TagSpecificType from, TagSpecificType to)
    {
        List<byte[]> next;
        if (_stash is { } stashed && SameLayout(stashed.Tag, to))
        {
            next = stashed.Data;
            _stash = null;
        }
        else if (_blankMemory) next = Clone(_blank = BlankRows(to));
        else if (_data.Count > 0) next = UnreadRows(to);
        else return;

        if (_data.Any(d => d.Length > 0)) _stash = (from, _data);
        _data = next;
        if (to.IsMifareClassic()) ResizeMifareClassic(to.MifareClassicBlocks());
    }

    /// <summary>Memory of one type is valid for the other (all MIFARE Classic sizes share a layout).</summary>
    private static bool SameLayout(TagSpecificType a, TagSpecificType b) =>
        a == b || (a.IsMifareClassic() && b.IsMifareClassic());

    /// <summary>A blank card of <paramref name="tag"/> with the identity typed so far.</summary>
    private List<byte[]> BlankRows(TagSpecificType tag)
    {
        var (uid, sak, atqa) = IdentityBytes();
        return BlankMemory.Create(tag, uid, sak, atqa);
    }

    private static List<byte[]> Clone(List<byte[]> rows) => rows.Select(r => (byte[])r.Clone()).ToList();

    /// <summary>One unread (empty) row per block / page of the type.</summary>
    private static List<byte[]> UnreadRows(TagSpecificType tag) =>
        Enumerable.Range(0, tag.IsMifareClassic() ? tag.MifareClassicBlocks() : tag.UltralightPages())
            .Select(_ => Array.Empty<byte>()).ToList();

    /// <summary>What a blank card of the current type and identity holds in a row; null past its end.</summary>
    private byte[]? TemplateRow(int row)
    {
        if (!BlankMemory.Supports(_tag)) return null;
        if (_template is null)
        {
            var (uid, sak, atqa) = IdentityBytes();
            _templateUidLength = uid.Length;
            _template = BlankMemory.Create(_tag, uid, sak, atqa);
        }
        return row < _template.Count ? _template[row] : null;
    }

    /// <summary>
    /// Template bytes that come from the card's identity (scanned or typed) rather than blank-card
    /// defaults: MIFARE Classic block 0 UID / BCC / SAK / ATQA, Ultralight UID and check bytes.
    /// </summary>
    private bool KnownFromIdentity(int row, int col)
    {
        // The template already contains the parsed identity. A render visits each cell,
        // including every unread/default byte, so never parse the UID here per cell.
        if (_tag.IsMifareClassic())
            return row == 0 && TemplateRow(row) is not null
                && (_templateUidLength switch { 4 => col < 8, 7 => col < 7, _ => false });
        if (_tag.IsUltralight() && (row < 2 || (row == 2 && col == 0)))
            return TemplateRow(row) is not null && _templateUidLength == 7;
        return false;
    }

    /// <summary>UID, SAK and ATQA as typed so far; unparsable fields count as empty.</summary>
    private (byte[] Uid, byte Sak, byte[] Atqa) IdentityBytes() => (
        Hex.TryParse(_uid, out var u) ? u : [],
        Hex.TryParse(_sak, out var s) && s.Length == 1 ? s[0] : (byte)0,
        Hex.TryParse(_atqa, out var a) ? SwapAtqa(a) : []);

    /// <summary>Blocks past the end of the chosen MIFARE Classic size (dropped on save).</summary>
    private int OverflowBlocks =>
        _tag.IsMifareClassic() ? Math.Max(0, _data.Count - _tag.MifareClassicBlocks()) : 0;

    public bool IsHf => _tag.SenseType() == TagSenseType.Hf;
    public bool IsMifareClassic => _tag.IsMifareClassic();
    public string UidLabel => IsHf ? "UID" : Strings.Cards_CardId;

    public string UidHint
    {
        get
        {
            if (IsHf) return "4/7/10 b";
            var len = _tag.LfIdLength();
            return len > 0 ? Loc.Plural(Strings.Plural_BytesHex, len) : "hex";
        }
    }

    /// <summary>Valid UID / ID lengths in bytes for the hex field ("4,7,10"); empty when any length goes.</summary>
    public string UidLengths => IsHf ? "4,7,10" : _tag.LfIdLength() is > 0 and var len ? len.ToString() : string.Empty;

    public string Uid
    {
        get => _uid;
        set
        {
            if (_uid == value) return;
            using var notifications = this.DelayChangeNotifications();
            SetMifareInfo(null);
            this.RaiseAndSetIfChanged(ref _uid, value);
            IdentityChanged();
            if (!IsHf)
            {
                this.RaisePropertyChanged(nameof(LfFields));
                this.RaisePropertyChanged(nameof(HasLfFields));
                if (HasLfFacilityFields) RaiseLfFacilityFields();
            }
            Touch();
        }
    }

    /// <summary>A random UID / ID can be made for the type (see <see cref="RandomUid.Supports"/>).</summary>
    public bool CanGenerateUid => RandomUid.Supports(_tag);

    /// <summary>
    /// Fills the UID / ID with a random one valid for the type; an HF UID keeps its length. The UID
    /// bytes in memory (MIFARE Classic block 0, Ultralight pages 0-2) follow when they were read.
    /// </summary>
    public ICommand GenerateUidCommand { get; }

    private void GenerateUid()
    {
        if (!CanGenerateUid) return;
        var length = Hex.TryParse(_uid, out var current) ? current.Length : 0;
        var uid = RandomUid.Generate(_tag, length);
        // Memory first, so whoever watches the UID sees the card as a whole.
        WriteUidToMemory(uid);
        Uid = Hex.Spaced(uid);
    }

    /// <summary>
    /// Writes <paramref name="uid"/> (with its check bytes) into the memory rows that hold it, as one
    /// undoable edit; the rest of block 0 (SAK, ATQA, manufacturer data) is kept. Unread rows stay unread.
    /// </summary>
    private void WriteUidToMemory(byte[] uid)
    {
        if (Memory is not { } memory || !BlankMemory.Supports(_tag)) return;
        var (_, sak, atqa) = IdentityBytes();
        var blank = BlankMemory.Create(_tag, uid, sak, atqa);
        int bytes;
        if (_tag.IsMifareClassic()) bytes = uid.Length == 4 ? 5 : uid.Length; // 4-byte UIDs are followed by their BCC
        else if (_tag.IsUltralight() && uid.Length == 7) bytes = 9;            // pages 0-1 and BCC1 in page 2
        else return;
        var source = blank.SelectMany(r => r).Take(bytes).ToArray();
        if (source.Length < bytes) return;
        for (var row = 0; row * memory.RowLength < bytes; row++)
            if (!memory.IsRead(row)) return;
        memory.Write(0, source);
    }

    /// <summary>Whether the ID can be built from a facility code and card number.</summary>
    public bool HasLfFacilityFields => _tag is TagSpecificType.FarpointePyramid or TagSpecificType.Paradox;
    public string? LfFacilityFormatHint => _tag == TagSpecificType.FarpointePyramid ? Strings.Cards_26BitFormat : null;

    /// <summary>Facility code of a Pyramid or Paradox ID; typing it rebuilds the ID.</summary>
    public string LfFacility
    {
        get => LfFacilityAndCard()?.Facility.ToString() ?? string.Empty;
        set
        {
            if (byte.TryParse(value, out var fc)) Uid = Hex.Spaced(EncodeLfFacilityAndCard(fc, LfFacilityAndCard()?.Card ?? 0));
        }
    }

    /// <summary>Card number of a Pyramid or Paradox ID; typing it rebuilds the ID.</summary>
    public string LfCardNumber
    {
        get => LfFacilityAndCard()?.Card.ToString() ?? string.Empty;
        set
        {
            if (ushort.TryParse(value, out var cn)) Uid = Hex.Spaced(EncodeLfFacilityAndCard(LfFacilityAndCard()?.Facility ?? 0, cn));
        }
    }

    private (byte Facility, ushort Card)? LfFacilityAndCard()
    {
        if (!HasLfFacilityFields || !Hex.TryParse(_uid, out var id) || id.Length != _tag.LfIdLength()) return null;
        if (_tag == TagSpecificType.Paradox)
            return ParadoxFrame.TryDecode(id, out var paradoxFacility, out var paradoxCard) ? (paradoxFacility, paradoxCard) : null;
        var (format, fc, cn) = PyramidFrame.Decode(id);
        return format == 26 && fc is { } facility ? ((byte)facility, (ushort)cn) : null;
    }

    private byte[] EncodeLfFacilityAndCard(byte facility, ushort card) =>
        _tag == TagSpecificType.Paradox ? ParadoxFrame.Encode(facility, card) : PyramidFrame.Encode26(facility, card);

    private void RaiseLfFacilityFields()
    {
        this.RaisePropertyChanged(nameof(LfFacility));
        this.RaisePropertyChanged(nameof(LfCardNumber));
    }

    /// <summary>What an LF ID encodes (card number, facility code…); empty for HF or an incomplete ID.</summary>
    public IReadOnlyList<ScanResultRow> LfFields =>
        !IsHf && Hex.TryParse(_uid, out var id)
            ? LfIdDecoder.Decode(_tag, id).Select(f => new ScanResultRow(f.Field, f.Value)).ToList()
            : Array.Empty<ScanResultRow>();

    public bool HasLfFields => LfFields.Count > 0;
    public string Sak
    {
        get => _sak;
        set
        {
            if (_sak == value) return;
            using var notifications = this.DelayChangeNotifications();
            SetMifareInfo(null);
            this.RaiseAndSetIfChanged(ref _sak, value);
            IdentityChanged();
            Touch();
        }
    }

    public string Atqa
    {
        get => _atqa;
        set
        {
            if (_atqa == value) return;
            using var notifications = this.DelayChangeNotifications();
            SetMifareInfo(null);
            this.RaiseAndSetIfChanged(ref _atqa, value);
            IdentityChanged();
            Touch();
        }
    }

    /// <summary>Block 0 / the UID pages of the blank-card template follow the identity as it is typed.</summary>
    private void IdentityChanged()
    {
        _template = null;
        if (_blank is { } old && BlankMemory.Supports(_tag))
        {
            // Rows of a hand-entered card left as laid down are blank-card memory too, so they follow as well.
            var next = BlankRows(_tag);
            var changed = false;
            for (var row = 0; row < Math.Min(_data.Count, Math.Min(old.Count, next.Count)); row++)
            {
                if (!_data[row].AsSpan().SequenceEqual(old[row]) || old[row].AsSpan().SequenceEqual(next[row])) continue;
                _data[row] = (byte[])next[row].Clone();
                changed = true;
            }
            _blank = next;
            if (changed)
            {
                // The same fixed rows follow the identity. Keep the editor and its selected
                // slice, resetting the edit baseline as when laying down blank memory.
                Memory?.ResetEditBaseline();
                ClearSectorTrailerDrafts();
                RefreshMemoryState(notifyData: false, preserveNdefRecords: true);
            }
        }
        Memory?.TemplateChanged();
    }
    public string Ats { get => _ats; set { if (_ats == value) return; SetMifareInfo(null); this.RaiseAndSetIfChanged(ref _ats, value); Touch(); } }

    /// <summary>Something differs from the card the editor was opened with.</summary>
    public bool IsDirty
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    // ---- Memory --------------------------------------------------------

    /// <summary>The memory as edited by the hex grid; rebuilt when the rows are replaced or the tag type changes.</summary>
    public HexBuffer? Memory
    {
        get => _memory;
        private set => this.RaiseAndSetIfChanged(ref _memory, value);
    }

    private int _selectedSector;
    private string? _sectorKeyADraft;
    private string? _sectorAccessBitsDraft;
    private string? _sectorKeyBDraft;
    private bool _writingTrailerField;

    public int SelectedSector
    {
        get => _selectedSector;
        set
        {
            var count = _tag.IsMifareClassic() ? MifareClassic.SectorOfBlock(_tag.MifareClassicBlocks() - 1) + 1 : 0;
            var selected = count > 0 ? Math.Clamp(value, 0, count - 1) : 0;
            if (_selectedSector == selected) return;
            ClearSectorTrailerDrafts();
            this.RaiseAndSetIfChanged(ref _selectedSector, selected);
            UpdateSelectedMemory();
            Touch();
        }
    }

    private HexBuffer? _selectedMemory;
    public HexBuffer? SelectedMemory => _selectedMemory;
    public ICommand ClearSectorCommand { get; }
    public ICommand UseDefaultSectorAccessBitsCommand { get; }

    /// <summary>Key A of the selected MIFARE Classic sector trailer (6 bytes hex; empty while unread).</summary>
    public string SectorKeyA
    {
        get => GetSectorTrailerField(_sectorKeyADraft, 0, 6);
        set => SetSectorTrailerField(ref _sectorKeyADraft, value, 0, 6, nameof(SectorKeyA));
    }

    /// <summary>Access bits of the selected MIFARE Classic sector trailer (3 bytes hex; empty while unread).</summary>
    public string SectorAccessBits
    {
        get => GetSectorTrailerField(_sectorAccessBitsDraft, 6, 3);
        set => SetSectorTrailerField(ref _sectorAccessBitsDraft, value, 6, 3, nameof(SectorAccessBits));
    }

    /// <summary>Key B of the selected MIFARE Classic sector trailer (6 bytes hex; empty while unread).</summary>
    public string SectorKeyB
    {
        get => GetSectorTrailerField(_sectorKeyBDraft, 10, 6);
        set => SetSectorTrailerField(ref _sectorKeyBDraft, value, 10, 6, nameof(SectorKeyB));
    }

    public bool IsSelectedKeyAUnknown =>
        _sectorKeyADraft is null && SelectedTrailerBlock() is { } block && _data[block].Length == 16
        && IsKeyUnknown(_selectedSector, keyA: true);

    public bool IsSelectedKeyBUnknown =>
        _sectorKeyBDraft is null && SelectedTrailerBlock() is { } block && _data[block].Length == 16
        && IsKeyUnknown(_selectedSector, keyA: false);

    public string UnknownKeyBadge => Strings.Cards_KeyUnknown;

    public string? SectorKeyATip => IsSelectedKeyAUnknown
        ? string.Concat(Strings.Common_KeyA, Strings.Cards_UnknownHeldAs00)
        : null;

    public string? SectorKeyBTip => IsSelectedKeyBUnknown
        ? string.Concat(Strings.Common_KeyB, Strings.Cards_UnknownHeldAs00)
        : null;

    public string? SectorTrailerError
    {
        get
        {
            if (!_tag.IsMifareClassic()) return null;
            var errors = new List<string>();
            if (_sectorKeyADraft is not null)
                errors.Add(string.Format(Strings.Cards_SectorKeyLength, Strings.Common_KeyA));
            if (_sectorKeyBDraft is not null)
                errors.Add(string.Format(Strings.Cards_SectorKeyLength, Strings.Common_KeyB));
            if (_sectorAccessBitsDraft is not null || HasInvalidSelectedAccessBits())
                errors.Add(Strings.Cards_InvalidWriteAccessConditions);
            return errors.Count == 0 ? null : string.Join(" ", errors);
        }
    }

    public bool CanFixSectorAccessBits =>
        _tag.IsMifareClassic() && (_sectorAccessBitsDraft is not null || HasInvalidSelectedAccessBits());

    private void UpdateSelectedMemory()
    {
        var memory = Memory;
        if (_tag.IsMifareClassic() && memory is not null)
        {
            var count = MifareClassic.SectorOfBlock(_tag.MifareClassicBlocks() - 1) + 1;
            var clamped = Math.Clamp(_selectedSector, 0, count - 1);
            if (_selectedSector != clamped) ClearSectorTrailerDrafts();
            this.RaiseAndSetIfChanged(ref _selectedSector, clamped, nameof(SelectedSector));
            memory = memory.Slice(MifareClassic.SectorFirstBlock(_selectedSector), MifareClassic.BlocksInSector(_selectedSector) - 1);
        }
        this.RaiseAndSetIfChanged(ref _selectedMemory, memory, nameof(SelectedMemory));
        RaiseSectorTrailer();
    }

    private int? SelectedTrailerBlock()
    {
        if (!_tag.IsMifareClassic()) return null;
        var block = MifareClassic.SectorTrailerBlock(_selectedSector);
        return block >= 0 && block < _data.Count && block < _tag.MifareClassicBlocks() ? block : null;
    }

    private bool HasInvalidSelectedAccessBits() =>
        SelectedTrailerBlock() is { } block
        && _data[block].Length == 16
        && !MifareClassic.AccessBitsValid(_data[block]);

    private string GetSectorTrailerField(string? draft, int offset, int length)
    {
        if (draft is not null) return draft;
        return SelectedTrailerBlock() is { } block && _data[block].Length == 16
            ? Hex.Spaced(_data[block][offset..(offset + length)])
            : string.Empty;
    }

    private void SetSectorTrailerField(ref string? draft, string? value, int offset, int length, string propertyName)
    {
        var next = value ?? string.Empty;
        if (string.Equals(GetSectorTrailerField(draft, offset, length), next, StringComparison.Ordinal)) return;
        if (SelectedTrailerBlock() is not { } block || Memory is not { } memory) return;

        if (Hex.TryParse(next, out var parsed) && parsed.Length == length)
        {
            draft = null;
            var row = _data[block];
            if (row.Length != 16 || !row.AsSpan(offset, length).SequenceEqual(parsed))
            {
                _writingTrailerField = true;
                try { memory.Write((long)block * 16 + offset, parsed); }
                finally { _writingTrailerField = false; }
            }
            this.RaisePropertyChanged(propertyName);
            RaiseSectorTrailerValidation();
            return;
        }

        draft = _data[block].Length == 0 && string.IsNullOrWhiteSpace(next) ? null : next;
        this.RaisePropertyChanged(propertyName);
        RaiseSectorTrailerValidation();
        Touch();
    }

    private void UseDefaultSectorAccessBits()
    {
        _sectorAccessBitsDraft = null;
        SectorAccessBits = "FF 07 80";
    }

    private void ClearSectorTrailerDrafts()
    {
        _sectorKeyADraft = null;
        _sectorAccessBitsDraft = null;
        _sectorKeyBDraft = null;
    }

    private void RaiseSectorTrailer()
    {
        this.RaisePropertyChanged(nameof(SectorKeyA));
        this.RaisePropertyChanged(nameof(SectorAccessBits));
        this.RaisePropertyChanged(nameof(SectorKeyB));
        RaiseSectorTrailerValidation();
    }

    private void RaiseSectorTrailerValidation()
    {
        this.RaisePropertyChanged(nameof(IsSelectedKeyAUnknown));
        this.RaisePropertyChanged(nameof(IsSelectedKeyBUnknown));
        this.RaisePropertyChanged(nameof(SectorKeyATip));
        this.RaisePropertyChanged(nameof(SectorKeyBTip));
        this.RaisePropertyChanged(nameof(SectorTrailerError));
        this.RaisePropertyChanged(nameof(CanFixSectorAccessBits));
    }

    /// <summary>Problems in the memory that would break the card (e.g. corrupt access bits).</summary>
    public string? MemoryWarning
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public bool HasData => _data.Any(d => d.Length > 0);

    public string DataSummary
    {
        get
        {
            var known = _data.Count(d => d.Length > 0);
            if (known == 0 && _data.Count > 0) return Strings.Cards_NotRead;
            if (_tag.IsMifareClassic())
            {
                // A sector counts once every one of its blocks was read (or entered).
                var blocks = _tag.MifareClassicBlocks();
                var sectors = MifareClassic.SectorOfBlock(blocks - 1) + 1;
                var full = Enumerable.Range(0, sectors).Count(s =>
                    Enumerable.Range(MifareClassic.SectorFirstBlock(s), MifareClassic.BlocksInSector(s))
                        .All(b => b < _data.Count && _data[b].Length > 0));
                return string.Format(Strings.Cards_SectorsOf, full, sectors);
            }
            if (_tag.IsUltralight()) return string.Format(Strings.Cards_PagesOf, known, _tag.UltralightPages());
            return known > 0 ? string.Format(Strings.Cards_DataRows, known) : Strings.Cards_IdentityOnly;
        }
    }

    /// <summary>Bytes per row: 16 for MIFARE Classic blocks, 4 for Ultralight pages.</summary>
    private int RowLength =>
        _data.FirstOrDefault(d => d.Length > 0)?.Length ?? (_tag.IsUltralight() ? 4 : 16);

    /// <summary>Forgets the memory, and any a type change set aside: a dump of another type no longer applies.</summary>
    public void ClearMemory()
    {
        _stash = null;
        SetData([]);
    }

    private void SetData(List<byte[]> rows)
    {
        _data = rows;
        RebuildRows();
        Touch();
    }

    private void RebuildRows()
    {
        if (_memory is not null) _memory.Changed -= OnMemoryChanged;
        ClearSectorTrailerDrafts();
        var mfc = _tag.IsMifareClassic();
        var ul = _tag.IsUltralight();
        var tag = _tag;
        // A card with no memory gets unread rows to edit; blank-card defaults are only their template,
        // so nothing passes for read data, and only rows the user edits are saved.
        _template = null;
        if (_data.Count == 0 && BlankMemory.Supports(tag)) _data = _blankMemory ? Clone(_blank = BlankRows(tag)) : UnreadRows(tag);
        // A partial read retains every unread row.
        if (mfc)
            while (_data.Count < tag.MifareClassicBlocks()) _data.Add([]);
        Memory = _data.Count == 0 ? null : new HexBuffer(_data, RowLength)
        {
            // MIFARE Classic sectors are set apart, each under a "Sector N · blocks a-b" heading,
            // so the gutter keeps just the block number, like the page number of other tags.
            RowLabel = row => $"{row:D3}",
            // Four Ultralight pages make a 16-byte line, as one READ returns them.
            RowsPerLine = ul ? 4 : 1,
            StartsGroup = row => mfc && MifareClassic.SectorFirstBlock(MifareClassic.SectorOfBlock(row)) == row,
            GroupHeader = row =>
            {
                if (!mfc || MifareClassic.SectorFirstBlock(MifareClassic.SectorOfBlock(row)) != row) return null;
                var sector = MifareClassic.SectorOfBlock(row);
                return (string.Format(Strings.Common_SectorN, sector), string.Format(Strings.Cards_BlocksRange, row, row + MifareClassic.BlocksInSector(sector) - 1));
            },
            Classify = (row, col) => mfc ? MifareCellKind(row, col) : ul ? UltralightCellKind(tag, row, col) : HexCellKind.Data,
            Describe = (row, col) => mfc ? DescribeMifare(row, col) : ul ? DescribeUltralight(tag, row, col) : null,
            Template = TemplateRow,
            TemplateKnown = KnownFromIdentity,
        };
        if (_memory is not null) _memory.Changed += OnMemoryChanged;
        UpdateSelectedMemory();
        RefreshMemoryState();
    }

    private void OnMemoryChanged(object? sender, EventArgs e)
    {
        if (!_writingTrailerField) ClearSectorTrailerDrafts();
        RefreshMemoryState(preserveNdefRecords: true);
        Touch();
    }

    private void RefreshMemoryState(bool notifyData = true, bool preserveNdefRecords = false)
    {
        if (notifyData) this.RaisePropertyChanged(nameof(HasData));
        this.RaisePropertyChanged(nameof(DataSummary));
        Ndef?.Refresh(preserveNdefRecords);
        RaiseProtection();
        RaiseSectorTrailer();

        var warnings = new List<string>();
        if (_tag.IsMifareClassic())
        {
            var blocks = _tag.MifareClassicBlocks();
            var bad = Enumerable.Range(0, Math.Min(_data.Count, blocks))
                .Where(b => MifareClassic.IsTrailer(b) && _data[b].Length == 16 && !MifareClassic.AccessBitsValid(_data[b]))
                .Select(MifareClassic.SectorOfBlock).ToArray();
            if (bad.Length > 0)
                warnings.Add(string.Format(Strings.Cards_InvalidAccessBits, string.Join(", ", bad)));
            if (UnknownKeyWarning is { } unknown) warnings.Add(unknown);
            if (OverflowBlocks > 0)
                warnings.Add(string.Format(Strings.Cards_SectorsDontFit, MifareClassic.SectorOfBlock(blocks),
                    MifareClassic.SectorOfBlock(_data.Count - 1), _tag.DisplayName()));
        }
        MemoryWarning = warnings.Count == 0 ? null : string.Join(" ", warnings);
    }

    private static HexCellKind MifareCellKind(int block, int col)
    {
        if (block == 0) return HexCellKind.Manufacturer;
        if (!MifareClassic.IsTrailer(block)) return HexCellKind.Data;
        return col switch { < 6 => HexCellKind.KeyA, < 10 => HexCellKind.AccessBits, _ => HexCellKind.KeyB };
    }

    private string DescribeMifare(int block, int col)
    {
        var sector = string.Format(Strings.Common_SectorN, MifareClassic.SectorOfBlock(block));
        if (block == 0)
        {
            var uid4 = _uid.Count(Uri.IsHexDigit) <= 8;
            var what = uid4
                ? col switch { < 4 => "UID", 4 => "BCC", 5 => "SAK", 6 or 7 => "ATQA", _ => Strings.Cards_ManufacturerData }
                : col < 7 ? "UID" : Strings.Cards_ManufacturerData;
            return $"{sector} · {what}";
        }
        if (!MifareClassic.IsTrailer(block)) return sector;
        var part = col switch { < 6 => Strings.Common_KeyA, < 9 => Strings.Cards_AccessBits2, 9 => Strings.Cards_UserByte, _ => Strings.Common_KeyB };
        if (col is < 6 or >= 10 && IsKeyUnknown(MifareClassic.SectorOfBlock(block), col < 6))
            part += Strings.Cards_UnknownHeldAs00;
        if (col is >= 6 and < 9 && _data[block].Length == 16)
            part += MifareClassic.AccessBitsValid(_data[block]) ? Strings.Cards_AccessBitsValid : Strings.Cards_AccessBitsInvalid;
        return string.Format(Strings.Cards_SectorTrailer, sector, part);
    }

    // ---- Unknown MIFARE Classic keys -------------------------------------

    /// <summary>
    /// The saved card marks this key unknown and its trailer bytes are still the ones it was
    /// opened with: typing a key in (or clearing the sector) makes it an ordinary value again.
    /// </summary>
    private bool IsKeyUnknown(int sector, bool keyA) =>
        (keyA ? _source.Extra.UnknownKeyA : _source.Extra.UnknownKeyB).Contains(sector)
        && StillUnknown(sector, keyA ? 0 : 10, _data);

    private bool StillUnknown(int sector, int offset, IReadOnlyList<byte[]> data)
    {
        var t = MifareClassic.SectorTrailerBlock(sector);
        return t < data.Count && data[t].Length == 16 && t < _source.Data.Count && _source.Data[t].Length == 16
            && data[t].AsSpan(offset, 6).SequenceEqual(_source.Data[t].AsSpan(offset, 6));
    }

    private List<int> StillUnknown(IEnumerable<int> sectors, int offset, IReadOnlyList<byte[]> data) =>
        sectors.Where(s => StillUnknown(s, offset, data)).Distinct().Order().ToList();

    /// <summary>Sectors whose key A / key B is unknown, for the memory and write warnings; null when none.</summary>
    public string? UnknownKeyWarning
    {
        get
        {
            if (!_tag.IsMifareClassic()) return null;
            var blocks = Math.Min(_data.Count, _tag.MifareClassicBlocks());
            var data = _data.Take(blocks).ToList();
            var a = StillUnknown(_source.Extra.UnknownKeyA, 0, data);
            var b = StillUnknown(_source.Extra.UnknownKeyB, 10, data);
            if (a.Count == 0 && b.Count == 0) return null;
            var parts = new List<string>();
            if (a.Count > 0) parts.Add(Loc.Plural(Strings.Cards_KeyAOfSectors, a.Count, string.Join(", ", a)));
            if (b.Count > 0) parts.Add(Loc.Plural(Strings.Cards_KeyBOfSectors, b.Count, string.Join(", ", b)));
            return string.Format(Strings.Cards_UnknownKeys, string.Join(Strings.Common_And, parts));
        }
    }

    /// <summary>
    /// The card's keys as the memory holds them, without repeats: MIFARE Classic keys A and B
    /// sector by sector (unknown ones left out), or the Ultralight EV1 / NTAG password while
    /// protection is on and it is set.
    /// </summary>
    public IReadOnlyList<byte[]> Keys()
    {
        var keys = new List<byte[]>();
        var seen = new HashSet<string>();
        void Add(byte[] key)
        {
            if (seen.Add(Convert.ToHexString(key))) keys.Add(key);
        }

        if (_tag.IsMifareClassic())
        {
            var blocks = Math.Min(_data.Count, _tag.MifareClassicBlocks());
            for (var s = 0; blocks > 0 && s <= MifareClassic.SectorOfBlock(blocks - 1); s++)
            {
                var t = MifareClassic.SectorTrailerBlock(s);
                if (t >= blocks || _data[t].Length != 16) continue;
                if (!IsKeyUnknown(s, keyA: true)) Add(_data[t][..6]);
                if (!IsKeyUnknown(s, keyA: false)) Add(_data[t][10..]);
            }
        }
        else if (Protection is { } p && p.IsEnabled(_tag) && p.Pwd.Any(b => b != 0))
            Add(p.Pwd.ToArray());
        return keys;
    }

    // Ultralight colors reuse the MIFARE Classic ones: UID = manufacturer, lock bytes = access
    // bits, configuration = key A, PWD / PACK (Ultralight C: 3DES key) = key B.
    private static HexCellKind UltralightCellKind(TagSpecificType tag, int page, int col)
    {
        var cfg0 = tag.UltralightCfg0Page();
        if (page < 2 || (page == 2 && col < 2)) return HexCellKind.Manufacturer;
        if (page == 2 || (page == tag.UltralightDynamicLockPage() && col < (tag == TagSpecificType.Mf0Icu2 ? 2 : 3)))
            return HexCellKind.AccessBits;
        if (cfg0 > 0 && page >= cfg0)
            return page < cfg0 + 2 ? HexCellKind.KeyA : page == cfg0 + 2 || col < 2 ? HexCellKind.KeyB : HexCellKind.Data;
        if (tag == TagSpecificType.Mf0Icu2 && page >= 0x2A)
            return page < CardTags.UlcFirstKeyPage ? HexCellKind.KeyA : HexCellKind.KeyB;
        return HexCellKind.Data;
    }

    private static string? DescribeUltralight(TagSpecificType tag, int page, int col)
    {
        switch (page)
        {
            case 0: return col < 3 ? "UID" : "BCC0";
            case 1: return "UID";
            case 2: return col switch { 0 => "BCC1", 1 => Strings.Cards_Internal, _ => Strings.Cards_StaticLockBytes };
            case 3: return tag.UltralightCfg0Page() > 0 && tag != TagSpecificType.Mf0Ul11 && tag != TagSpecificType.Mf0Ul21
                ? Strings.Cards_CapabilityContainer : "OTP";
        }
        if (page == tag.UltralightDynamicLockPage())
            return tag == TagSpecificType.Mf0Icu2 ? (col < 2 ? Strings.Cards_DynamicLockBytes : "RFU")
                : col < 3 ? Strings.Cards_DynamicLockBytes : "RFUI";
        var cfg0 = tag.UltralightCfg0Page();
        if (cfg0 > 0 && page >= cfg0)
        {
            var ntag = tag is not (TagSpecificType.Mf0Ul11 or TagSpecificType.Mf0Ul21);
            return (page - cfg0, col) switch
            {
                (0, 0) => ntag ? "CFG0 · MIRROR" : "CFG0 · MOD",
                (0, 1) => "CFG0 · RFUI",
                (0, 2) => ntag ? "CFG0 · MIRROR_PAGE" : "CFG0 · RFUI",
                (0, 3) => Strings.Cards_Cfg0Auth0,
                (1, 0) => "CFG1 · ACCESS (PROT, CFGLCK, AUTHLIM…)",
                (1, 1) => "CFG1 · RFUI",
                (1, 2) => "CFG1 · RFUI",
                (1, 3) => "CFG1 · RFUI",
                (2, _) => Strings.Cards_PwdReadsBack,
                (3, < 2) => Strings.Cards_PackReadsBack,
                _ => "RFUI",
            };
        }
        if (tag == TagSpecificType.Mf0Icu2)
            return page switch
            {
                0x29 => Strings.Cards_Counter16,
                0x2A => Strings.Cards_Auth0FirstProtected,
                0x2B => Strings.Cards_Auth1,
                >= CardTags.UlcFirstKeyPage and < CardTags.UlcFirstKeyPage + 4 => Strings.Cards_UlcKeyNotReadable,
                _ => null,
            };
        return null;
    }

    /// <summary>Ultralight / NTAG memory: drives the page legend of the memory editor.</summary>
    public bool IsUltralight => _tag.IsUltralight();

    /// <summary>The Ultralight type has configuration pages (EV1 / NTAG21x / Ultralight C).</summary>
    public bool HasUltralightConfig => _tag.UltralightCfg0Page() > 0 || _tag == TagSpecificType.Mf0Icu2;

    /// <summary>Legend of the key-colored pages: the password or, on Ultralight C, the 3DES key.</summary>
    public string UltralightKeyLegend => _tag == TagSpecificType.Mf0Icu2 ? Strings.Cards_Legend3DesKey : "■ PWD/PACK";

    // ---- NDEF ----------------------------------------------------------

    /// <summary>The NDEF message in an Ultralight / NTAG card's memory: viewed and edited as records.</summary>
    public NdefEditorViewModel Ndef { get; }

    /// <summary>Puts a new NDEF data area (from page 4) and capability container into the memory as one edit each.</summary>
    private void WriteNdef(byte[] area, byte[]? capabilityContainer)
    {
        if (Memory is not { } memory) return;
        if (capabilityContainer is not null) memory.Write(3 * 4, capabilityContainer);
        // Rows past the message that were not read stay unread; read ones are zeroed.
        var end = area.Length;
        while (end > 0 && area[end - 1] == 0 && !memory.IsRead((Type2Ndef.FirstPage * 4 + end - 1) / 4)) end--;
        memory.Write(Type2Ndef.FirstPage * 4, area.AsSpan(0, end));
    }

    // ---- Password protection (Ultralight EV1 / NTAG21x) ------------------

    /// <summary>The type keeps a password in its configuration pages.</summary>
    public bool HasPasswordConfig => _tag.UltralightCfg0Page() > 0;

    /// <summary>The settings as the memory holds them; null when the configuration pages were not read.</summary>
    public UltralightProtection? Protection => UltralightProtection.FromPages(_data, _tag);

    public bool HasProtection => Protection is not null;

    public string ProtectionSummary => Protection?.Summary(_tag)
        ?? Strings.Cards_ConfigPagesNotRead;

    public string? ProtectionNote => Strings.Cards_ProtectionNote;

    /// <summary>AUTH0 lies within the memory: pages from it on need the password.</summary>
    public bool IsProtected
    {
        get => Protection?.IsEnabled(_tag) == true;
        set
        {
            if (value == IsProtected) return;
            SetProtection(p => p with { Auth0 = value ? (byte)Math.Max(Type2Ndef.FirstPage, (int)_lastAuth0) : UltralightProtection.Off });
        }
    }

    // AUTH0 to come back to when protection is switched on again.
    private byte _lastAuth0 = Type2Ndef.FirstPage;

    /// <summary>First protected page (AUTH0), as typed.</summary>
    public decimal? ProtectFrom
    {
        get => Protection is { } p && p.IsEnabled(_tag) ? p.Auth0 : null;
        set
        {
            if (value is not { } page || page < 0 || page >= _tag.UltralightPages()) return;
            _lastAuth0 = (byte)page;
            SetProtection(p => p with { Auth0 = (byte)page });
        }
    }

    public int LastPage => Math.Max(0, _tag.UltralightPages() - 1);

    /// <summary>PROT: reading needs the password too, not just writing.</summary>
    public bool ReadProtected
    {
        get => Protection?.ReadProtected == true;
        set => SetProtection(p => p with { ReadProtected = value });
    }

    private TagSpecificType _authLimitTag;

    /// <summary>The AUTHLIM choices, kept while the type stays so the list isn't reset.</summary>
    public IReadOnlyList<AuthLimitOption> AuthLimitOptions
    {
        get
        {
            if (field is null || _authLimitTag != _tag)
            {
                _authLimitTag = _tag;
                field = AuthLimitOption.For(_tag);
            }
            return field;
        }
    }

    public AuthLimitOption? SelectedAuthLimit
    {
        get => AuthLimitOptions.FirstOrDefault(o => o.Value == (Protection?.AuthLimit ?? 0));
        set
        {
            if (value?.Value is { } limit) SetProtection(p => p with { AuthLimit = limit });
        }
    }

    /// <summary>PWD as hex; only a complete 4-byte value goes into the memory.</summary>
    public string Password
    {
        get => Protection is { } p ? Hex.Spaced(p.Pwd) : string.Empty;
        set
        {
            if (Hex.TryParse(value, out var pwd) && pwd.Length == 4) SetProtection(p => p with { Pwd = pwd });
        }
    }

    /// <summary>PACK (the card's answer to the password) as hex; only a complete 2-byte value is kept.</summary>
    public string Pack
    {
        get => Protection is { } p ? Hex.Spaced(p.Pack) : string.Empty;
        set
        {
            if (Hex.TryParse(value, out var pack) && pack.Length == 2) SetProtection(p => p with { Pack = pack });
        }
    }

    /// <summary>Writes changed settings into the configuration pages (one undoable edit).</summary>
    private void SetProtection(Func<UltralightProtection, UltralightProtection> change)
    {
        if (Protection is not { } current || Memory is not { } memory) return;
        var next = change(current);
        var cfg0 = _tag.UltralightCfg0Page();
        var pages = new byte[16];
        for (var i = 0; i < 4; i++) _data[cfg0 + i].CopyTo(pages, i * 4);
        pages[3] = next.Auth0;
        pages[4] = next.Access(pages[4]);
        next.Pwd.CopyTo(pages, 8);
        next.Pack.CopyTo(pages, 12);
        memory.Write((long)cfg0 * 4, pages);
    }

    private void RaiseProtection()
    {
        if (Protection is { } p && p.IsEnabled(_tag)) _lastAuth0 = p.Auth0;
        this.RaisePropertyChanged(nameof(Protection));
        this.RaisePropertyChanged(nameof(HasProtection));
        this.RaisePropertyChanged(nameof(ProtectionSummary));
        this.RaisePropertyChanged(nameof(IsProtected));
        this.RaisePropertyChanged(nameof(ProtectFrom));
        this.RaisePropertyChanged(nameof(LastPage));
        this.RaisePropertyChanged(nameof(ReadProtected));
        this.RaisePropertyChanged(nameof(AuthLimitOptions));
        this.RaisePropertyChanged(nameof(SelectedAuthLimit));
        this.RaisePropertyChanged(nameof(Password));
        this.RaisePropertyChanged(nameof(Pack));
    }

    /// <summary>
    /// Replaces identity and memory with freshly read data (e.g. a dump of the
    /// scanned card) while keeping the name and color the user picked.
    /// </summary>
    public void ReplaceContent(CardSave card)
    {
        var (uid, sak, atqa) = IdentityBytes();
        _mifareInfo = card.Extra.MifareInfo ?? (card.Tag == _tag && card.Uid.AsSpan().SequenceEqual(uid)
            && card.Sak == sak && card.Atqa.AsSpan().SequenceEqual(atqa) ? _mifareInfo : null);
        card.Id = _source.Id;
        card.Folder = _source.Folder;
        _source = card;
        _uid = Hex.Spaced(card.Uid);
        _sak = card.Sak.ToString("X2");
        _atqa = Hex.Spaced(SwapAtqa(card.Atqa));
        _ats = Hex.Spaced(card.Ats);
        this.RaisePropertyChanged(nameof(Uid));
        RaiseLfFacilityFields();
        this.RaisePropertyChanged(nameof(Sak));
        this.RaisePropertyChanged(nameof(Atqa));
        this.RaisePropertyChanged(nameof(Ats));
        // The new identity and memory come as read: no SAK / ATQA or size adapting.
        _stash = null;
        _data = card.Data.Select(d => (byte[])d.Clone()).ToList();
        var tag = card.Tag == TagSpecificType.Undefined ? TagSpecificType.Mifare1024 : card.Tag;
        if (tag != _tag) SetTag(tag);
        else
        {
            RebuildRows();
            Touch();
        }
        RaiseDesfireProperties();
    }

    // ---- Dirty tracking ------------------------------------------------

    private void Touch()
    {
        // Called from setters before the constructor sets the baseline.
        if (_baseline.Length == 0) return;
        IsDirty = Fingerprint() != _baseline;
        ParserResults.ScheduleParse(Draft(), debounceMs: 250);
    }

    private string Fingerprint()
    {
        static string N(string? s) => new string((s ?? string.Empty)
            .Where(c => !char.IsWhiteSpace(c) && c != ':' && c != '-').ToArray()).ToUpperInvariant();

        var sb = new StringBuilder();
        sb.Append(_name).Append('|').Append(CardSave.NormalizeColor(_color)).Append('|').Append((int)_tag)
          .Append('|').Append(N(_uid));
        if (IsHf) sb.Append('|').Append(N(_sak)).Append('|').Append(N(_atqa)).Append('|').Append(N(_ats));
        foreach (var row in _data) sb.Append('|').Append(Convert.ToHexString(row));
        sb.Append('|').Append(_mifareInfo?.ToJson().ToJsonString())
          .Append('|').Append(_source.Extra.Desfire?.ToJson().ToJsonString())
          .Append('|').Append(_sectorKeyADraft)
          .Append('|').Append(_sectorAccessBitsDraft)
          .Append('|').Append(_sectorKeyBDraft);
        return sb.ToString();
    }

    // ---- Build ---------------------------------------------------------

    /// <summary>The card as entered so far, unvalidated: identity fields that don't parse yet count as empty.</summary>
    public CardSave Draft()
    {
        var (uid, sak, atqa) = IdentityBytes();
        var card = _source.Clone();
        card.Id = _source.Id;
        card.Tag = _tag;
        card.Uid = uid;
        card.Sak = sak;
        card.Atqa = atqa;
        card.Ats = Hex.TryParse(_ats, out var ats) ? ats : [];
        card.Data = _data.Take(_data.Count - OverflowBlocks).Select(d => (byte[])d.Clone()).ToList();
        card.Extra.MifareInfo = _tag.IsMifareClassic() ? _mifareInfo : null;
        return card;
    }

    /// <summary>Validates fields while they are being typed, returning an error message for incomplete input.</summary>
    internal string? ValidateFields(out (byte[] Uid, byte Sak, byte[] Atqa, byte[] Ats) identity)
    {
        identity = ([], 0, [], []);
        if (string.IsNullOrWhiteSpace(Name)) return Strings.Common_EnterName;

        if (!Hex.TryParse(Uid, out var uid)) return string.Format(Strings.Cards_MustBeHex, UidLabel);
        byte sak = 0;
        byte[] atqa = [], ats = [];
        if (IsHf)
        {
            if (uid.Length is not (4 or 7 or 10)) return Strings.Cards_UidLength;
            if (!Hex.TryParse(Sak, out var sakBytes)) return string.Format(Strings.Cards_MustBeHex, "SAK");
            if (sakBytes.Length != 1) return Strings.Cards_SakLength;
            sak = sakBytes[0];
            if (!Hex.TryParse(Atqa, out atqa)) return string.Format(Strings.Cards_MustBeHex, "ATQA");
            if (atqa.Length != 2) return Strings.Cards_AtqaLength;
            atqa = SwapAtqa(atqa); // field is big-endian (00 04); store device order (04 00)
            if (!Hex.TryParse(Ats, out ats)) return string.Format(Strings.Cards_MustBeHex, "ATS");
            if (_tag.IsMifareClassic())
            {
                if (_sectorKeyADraft is not null)
                    return string.Format(Strings.Cards_SectorKeyLength, Strings.Common_KeyA);
                if (_sectorKeyBDraft is not null)
                    return string.Format(Strings.Cards_SectorKeyLength, Strings.Common_KeyB);
                if (_sectorAccessBitsDraft is not null)
                    return Strings.Cards_InvalidWriteAccessConditions;
            }
        }
        else
        {
            var len = _tag.LfIdLength();
            if (len > 0 && uid.Length != len)
                return string.Format(Strings.Cards_IdLength, _tag.DisplayName(), len);
        }

        identity = (uid, sak, atqa, ats);
        return null;
    }

    /// <summary>Validates the form and returns the updated card; throws with a user-facing message.</summary>
    public CardSave Build()
    {
        if (ValidateFields(out var identity) is { } error) throw new FormatException(error);
        return BuildValidated(identity);
    }

    internal CardSave? BuildIfValid() => ValidateFields(out var identity) is null ? BuildValidated(identity) : null;

    private CardSave BuildValidated((byte[] Uid, byte Sak, byte[] Atqa, byte[] Ats) identity)
    {
        var (uid, sak, atqa, ats) = identity;
        var card = _source.Clone();
        card.Id = _source.Id;
        card.Name = Name.Trim();
        card.Color = CardSave.NormalizeColor(Color);
        card.Tag = _tag;
        card.Uid = uid;
        card.Sak = sak;
        card.Atqa = atqa;
        card.Ats = ats;
        card.Data = _data.Take(_data.Count - OverflowBlocks).Select(d => (byte[])d.Clone()).ToList();
        card.Extra.MifareInfo = _tag.IsMifareClassic() ? _mifareInfo : null;
        card.Extra.UnknownKeyA = _tag.IsMifareClassic() ? StillUnknown(_source.Extra.UnknownKeyA, 0, card.Data) : [];
        card.Extra.UnknownKeyB = _tag.IsMifareClassic() ? StillUnknown(_source.Extra.UnknownKeyB, 10, card.Data) : [];
        if (_tag != _source.Tag) card.Extra.UltralightPasswordKnown = false;

        // Rows a card without memory got for editing are saved only once one is entered; a dump
        // that read nothing keeps its unread rows.
        if (_source.Data.Count == 0 && card.Data.All(row => row.Length == 0)) card.Data.Clear();

        // Keep block 0 in step with an edited identity so dumps stay consistent.
        var identityChanged = !uid.SequenceEqual(_source.Uid) || sak != _source.Sak || !atqa.SequenceEqual(_source.Atqa);
        if (identityChanged && _tag.IsMifareClassic() && card.Data.Count > 0 && card.Data[0].Length == 16 && uid.Length == 4)
        {
            var b0 = (byte[])card.Data[0].Clone();
            uid.CopyTo(b0, 0);
            b0[4] = (byte)(uid[0] ^ uid[1] ^ uid[2] ^ uid[3]);
            b0[5] = sak;
            atqa.CopyTo(b0, 6);
            card.Data[0] = b0;
        }
        return card;
    }

    /// <summary>
    /// Converts ATQA between the high-byte-first form shown and typed in this editor (00 04,
    /// like ChameleonUltraGUI) and the low-byte-first order the card is stored and sent in (04 00).
    /// </summary>
    private static byte[] SwapAtqa(byte[] atqa) => CardTags.SwapAtqa(atqa);
}
