using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;
using System.Windows.Input;
using ChameLab.Behaviors;
using ChameLab.Models;
using ChameLab.Protocol;
using ReactiveUI;
using ChameLab.Localization;

namespace ChameLab.ViewModels;

/// <summary>What an NDEF record is edited as.</summary>
public enum NdefRecordKind
{
    Link,
    Phone,
    Email,
    Sms,
    Geo,
    Contact,
    Text,
    Wifi,
    AndroidApp,
    Mime,
    Raw,
}

public static class NdefRecordKindExtensions
{
    public static string Label(this NdefRecordKind k) => k switch
    {
        NdefRecordKind.Link => Strings.Cards_LinkURI,
        NdefRecordKind.Phone => Strings.Cards_PhoneNumber,
        NdefRecordKind.Email => Strings.Cards_Email,
        NdefRecordKind.Sms => Strings.Cards_TextMessageSMS,
        NdefRecordKind.Geo => Strings.Cards_Location,
        NdefRecordKind.Contact => Strings.Cards_ContactVCard,
        NdefRecordKind.Text => Strings.Cards_Text,
        NdefRecordKind.Wifi => Strings.Cards_WiFiNetwork,
        NdefRecordKind.AndroidApp => Strings.Cards_AndroidApp,
        NdefRecordKind.Mime => Strings.Cards_MIMEData,
        _ => Strings.Cards_RawRecord,
    };

    public static string Label(this NdefTnf t) => t switch
    {
        NdefTnf.Empty => Strings.Common_Empty,
        NdefTnf.WellKnown => Strings.Ndef_TnfWellKnown,
        NdefTnf.Media => Strings.Ndef_TnfMedia,
        NdefTnf.AbsoluteUri => Strings.Ndef_TnfAbsoluteUri,
        NdefTnf.External => Strings.Ndef_TnfExternal,
        _ => Strings.Common_Unknown,
    };
}

/// <summary>
/// NDEF editor of an Ultralight / NTAG card's memory: the records of the message on the card,
/// edited in place. Every valid change goes straight into the pages (as an ordinary, undoable
/// memory edit); a change to the memory made elsewhere (hex editor, dump) reloads the list.
/// </summary>
public sealed class NdefEditorViewModel : ViewModelBase, IReorderableList
{
    private readonly Func<(IReadOnlyList<byte[]> Pages, TagSpecificType Tag)> _memory;
    private readonly Action<byte[], byte[]?> _write;
    // Set while this editor writes the memory, so the change it causes doesn't reload the list.
    private bool _writing;
    private TagSpecificType _lastTag;
    private Type2NdefArea? _lastArea;

    /// <param name="memory">The card's pages and type as they are now.</param>
    /// <param name="write">Writes a new data area (from page 4) and, when not null, the capability container (page 3).</param>
    public NdefEditorViewModel(
        Func<(IReadOnlyList<byte[]> Pages, TagSpecificType Tag)> memory, Action<byte[], byte[]?> write)
    {
        _memory = memory;
        _write = write;
        AddCommand = ReactiveCommand.Create<NdefRecordKind>(kind =>
        {
            Records.Add(new NdefRecordEditorViewModel(kind, RecordsEdited));
            RecordsEdited();
        });
        RemoveCommand = ReactiveCommand.Create<NdefRecordEditorViewModel>(r =>
        {
            Records.Remove(r);
            RecordsEdited();
        });
        Records.CollectionChanged += (_, _) =>
        {
            this.RaisePropertyChanged(nameof(HasRecords));
            this.RaisePropertyChanged(nameof(CanReorder));
        };
    }

    public ObservableCollection<NdefRecordEditorViewModel> Records { get; } = [];

    public bool HasRecords => Records.Count > 0;

    /// <summary>The memory holds a message area to edit: read, of an Ultralight / NTAG card.</summary>
    public bool CanEdit
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>How many records there are, or why there is no message yet.</summary>
    public string Summary
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = string.Empty;

    /// <summary>Bytes the records take on the card and what is left, e.g. "58 of 137 bytes · 79 left".</summary>
    public string Usage
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    } = string.Empty;

    /// <summary>The records take more bytes than the card holds, so they can't go into the memory.</summary>
    public bool IsOverCapacity
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>Why the message on the card can't be read (not formatted, malformed); null when fine.</summary>
    public string? Error
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>Why the edited records can't go into the memory (too long for the card); null when they can.</summary>
    public string? EditError
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    public ICommand AddCommand { get; }
    public ICommand RemoveCommand { get; }

    /// <summary>Reads the message again from the memory, unless this editor just wrote it.</summary>
    public void Refresh(bool preserveUnchanged = false)
    {
        var (pages, tag) = _memory();
        if (!tag.IsUltralight() || pages.Count == 0 || pages.All(p => p.Length == 0))
        {
            // Nothing read yet (a scan without a dump, a card typed in): no message to show, but
            // records added here start a new one.
            if (_writing) return;
            if (Records.Count > 0) Records.Clear();
            _lastTag = tag;
            _lastArea = null;
            CanEdit = tag.IsUltralight() && pages.Count > 0;
            Summary = CanEdit ? Strings.Ndef_NotReadYet : string.Empty;
            Usage = string.Empty;
            IsOverCapacity = false;
            Error = EditError = null;
            return;
        }
        var area = Type2Ndef.Read(pages, tag);
        CanEdit = true;
        Error = area.Error;
        var previous = _lastTag == tag ? _lastArea : null;
        _lastTag = tag;
        _lastArea = area;
        if (_writing) return;

        var current = area.Records ?? [];
        if (preserveUnchanged && previous is not null)
        {
            var old = previous.Records ?? [];
            if (old.Count == current.Count && old.Zip(current).All(pair => SameRecord(pair.First, pair.Second))
                && previous.IsFormatted == area.IsFormatted && previous.Capacity == area.Capacity
                && previous.PrefixLength == area.PrefixLength && previous.MessageLength == area.MessageLength
                && (previous.Records is null) == (area.Records is null) && previous.Error == area.Error) return;

            if (Records.Count == old.Count)
            {
                for (var i = 0; i < Math.Min(old.Count, current.Count); i++)
                    if (!SameRecord(old[i], current[i])) Records[i] = NdefRecordEditorViewModel.From(current[i], RecordsEdited);
                while (Records.Count > current.Count) Records.RemoveAt(Records.Count - 1);
                for (var i = Records.Count; i < current.Count; i++)
                    Records.Add(NdefRecordEditorViewModel.From(current[i], RecordsEdited));
                EditError = null;
                Count(area.Records is null ? null : area.MessageLength, area, tag);
                return;
            }
        }

        if (Records.Count > 0) Records.Clear();
        foreach (var r in current) Records.Add(NdefRecordEditorViewModel.From(r, RecordsEdited));
        EditError = null;
        Count(area.Records is null ? null : area.MessageLength, area, tag);
    }

    private static bool SameRecord(NdefRecord a, NdefRecord b) => a.Tnf == b.Tnf
        && a.Type.AsSpan().SequenceEqual(b.Type) && a.Id.AsSpan().SequenceEqual(b.Id)
        && a.Payload.AsSpan().SequenceEqual(b.Payload);

    /// <summary>Updates the record count and the bytes taken for a message of <paramref name="messageLength"/> bytes (null: none to count).</summary>
    private void Count(int? messageLength, Type2NdefArea area, TagSpecificType tag)
    {
        Summary = Records.Count switch
        {
            0 => Strings.Ndef_NoRecords,
            var n => Loc.Plural(Strings.Plural_Records, n),
        };
        var prefix = area.IsFormatted ? area.PrefixLength : 0;
        var capacity = area.IsFormatted ? area.Capacity : Type2Ndef.DefaultCapacity(tag);
        if (messageLength is not { } length)
        {
            Usage = string.Empty;
            IsOverCapacity = false;
            return;
        }
        var used = Type2Ndef.UsedBytes(prefix, length);
        IsOverCapacity = used > capacity;
        Usage = IsOverCapacity
            ? string.Format(Strings.Ndef_BytesOver, used, capacity, used - capacity)
            : string.Format(Strings.Ndef_BytesLeft, used, capacity, capacity - used);
    }

    /// <summary>
    /// After every edit: puts the records into the memory once all are valid and fit the card;
    /// otherwise the memory keeps the last valid message and the mistake is shown.
    /// </summary>
    private void RecordsEdited()
    {
        var (pages, tag) = _memory();
        // The bytes are counted over the records that build; a record's own mistake is shown on it.
        var built = new List<NdefRecord>();
        var valid = true;
        foreach (var record in Records)
        {
            if (record.TryBuild(out var value)) built.Add(value);
            else valid = false;
        }
        if (built.Any(r => r.Type.Length > byte.MaxValue || r.Id.Length > byte.MaxValue))
        {
            EditError = Strings.Ndef_TypeTooLong;
            return;
        }
        var message = Ndef.Encode(built);
        Count(message.Length, Type2Ndef.Read(pages, tag), tag);
        if (!valid || IsOverCapacity)
        {
            EditError = null;
            return;
        }
        if (Type2Ndef.TryBuild(pages, tag, message, out var result, out var error))
        {
            EditError = null;
            _writing = true;
            try { _write(result.Area, result.CapabilityContainer); }
            catch (FormatException ex) { EditError = ex.Message; }
            finally { _writing = false; }
        }
        else EditError = error;
    }

    // ---- Dragging records into place (ListReorder) ----

    public bool CanReorder => Records.Count > 1;
    public System.Collections.IList ReorderItems => Records;
    public string ReorderKey(object item) => ((NdefRecordEditorViewModel)item).Key;
    public void OpenItem(object item) { /* A record is edited in place. */ }
    public void MoveItem(int from, int to) => Records.Move(from, to);
    public void CommitOrder() => RecordsEdited();
}

/// <summary>One record being edited: the fields of its kind, turned into an <see cref="NdefRecord"/> by <see cref="Build"/>.</summary>
public sealed class NdefRecordEditorViewModel(NdefRecordKind kind, Action changed, NdefRecord? original = null) : ViewModelBase
{
    private readonly byte[] _id = original?.Id ?? [];
    private bool _modified = original is null;
    private readonly NdefRecordKind _kind = kind;
    private string _uri = "https://";
    private string _phone = string.Empty;
    private string _email = string.Empty;
    private string _subject = string.Empty;
    private string _message = string.Empty;
    private string _latitude = string.Empty;
    private string _longitude = string.Empty;
    private string _name = string.Empty;
    private string _organization = string.Empty;
    private string _website = string.Empty;
    private string _text = string.Empty;
    private string _language = "en";
    private string _ssid = string.Empty;
    private NdefWifiAuth _wifiAuth = NdefWifiAuth.Wpa2Personal;
    private string _wifiKey = string.Empty;
    private string _package = string.Empty;
    private string _mimeType = "text/plain";
    private string _mimeContent = string.Empty;
    private NdefTnf _rawTnf = NdefTnf.WellKnown;
    private string _rawType = string.Empty;
    private string _rawPayload = string.Empty;

    /// <summary>An editor for a record read from the card, in the kind that shows it best.</summary>
    public static NdefRecordEditorViewModel From(NdefRecord r, Action changed)
    {
        var isUri = Ndef.TryUri(r, out var uri);
        var isText = Ndef.TryText(r, out var text, out var lang);
        var isWifi = Ndef.TryWifi(r, out var wifi);
        var isApp = Ndef.TryAndroidApp(r, out var package);
        // Links phones act on (call, email, SMS, map) get fields of their own.
        var isPhone = NdefUris.TryPhone(uri, out var phone);
        var isEmail = NdefUris.TryEmail(uri, out var email);
        var isSms = NdefUris.TrySms(uri, out var sms);
        var isGeo = NdefUris.TryGeo(uri, out var geo);
        var isContact = NdefVCard.TryParse(r.Tnf == NdefTnf.Media ? r.TypeText : "", r.Payload, out var contact);
        var payloadText = Ndef.PayloadText(r.Payload);
        var kind = isPhone ? NdefRecordKind.Phone
            : isEmail ? NdefRecordKind.Email
            : isSms ? NdefRecordKind.Sms
            : isGeo ? NdefRecordKind.Geo
            : isContact ? NdefRecordKind.Contact
            : isUri ? NdefRecordKind.Link
            : isText ? NdefRecordKind.Text
            : isWifi ? NdefRecordKind.Wifi
            : isApp ? NdefRecordKind.AndroidApp
            : r.Tnf == NdefTnf.Media && payloadText is not null ? NdefRecordKind.Mime
            : NdefRecordKind.Raw;
        return new NdefRecordEditorViewModel(kind, changed, r)
        {
            _uri = uri,
            _phone = isPhone ? phone : isSms ? sms.Number : isContact ? contact.Phone : string.Empty,
            _email = isContact ? contact.Email : email.Address,
            _name = isContact ? contact.Name : string.Empty,
            _organization = isContact ? contact.Organization : string.Empty,
            _website = isContact ? contact.Website : string.Empty,
            _subject = email.Subject,
            _message = isSms ? sms.Body : email.Body,
            _latitude = isGeo ? Coordinate(geo.Latitude) : string.Empty,
            _longitude = isGeo ? Coordinate(geo.Longitude) : string.Empty,
            _text = text,
            _language = lang.Length > 0 ? lang : "en",
            _ssid = wifi.Ssid,
            _wifiAuth = wifi.Auth,
            _wifiKey = wifi.Key,
            _package = package,
            _mimeType = r.Tnf == NdefTnf.Media ? r.TypeText : "text/plain",
            _mimeContent = payloadText ?? string.Empty,
            _rawTnf = r.Tnf is NdefTnf.Unchanged ? NdefTnf.Unknown : r.Tnf,
            _rawType = r.TypeText,
            _rawPayload = Hex.Spaced(r.Payload),
        };
    }

    public IReadOnlyList<NdefWifiAuth> WifiAuths { get; } = Enum.GetValues<NdefWifiAuth>();
    public IReadOnlyList<NdefTnf> Tnfs { get; } =
        [NdefTnf.WellKnown, NdefTnf.Media, NdefTnf.AbsoluteUri, NdefTnf.External, NdefTnf.Unknown, NdefTnf.Empty];

    /// <summary>Identity for dragging; a record keeps it for as long as it is in the list.</summary>
    public string Key { get; } = Guid.NewGuid().ToString("N");

    /// <summary>What the record is edited as; fixed once added.</summary>
    public NdefRecordKind Kind => _kind;

    public string Title => _kind.Label();

    /// <summary>The <c>Icon.*</c> key of the kind's icon.</summary>
    public string IconKey => "ndef" + _kind;

    public bool IsLink => _kind == NdefRecordKind.Link;
    public bool IsPhone => _kind == NdefRecordKind.Phone;
    public bool IsEmail => _kind == NdefRecordKind.Email;
    public bool IsSms => _kind == NdefRecordKind.Sms;
    public bool IsGeo => _kind == NdefRecordKind.Geo;
    public bool IsContact => _kind == NdefRecordKind.Contact;

    /// <summary>The number of a phone or SMS record.</summary>
    public bool HasNumber => _kind is NdefRecordKind.Phone or NdefRecordKind.Sms;

    /// <summary>The message of an email or SMS record.</summary>
    public bool HasMessage => _kind is NdefRecordKind.Email or NdefRecordKind.Sms;
    public bool IsText => _kind == NdefRecordKind.Text;
    public bool IsWifi => _kind == NdefRecordKind.Wifi;
    public bool IsAndroidApp => _kind == NdefRecordKind.AndroidApp;
    public bool IsMime => _kind == NdefRecordKind.Mime;
    public bool IsRaw => _kind == NdefRecordKind.Raw;

    public string Uri { get => _uri; set { this.RaiseAndSetIfChanged(ref _uri, value); Edited(); } }
    public string Phone { get => _phone; set { this.RaiseAndSetIfChanged(ref _phone, value); Edited(); } }
    public string Email { get => _email; set { this.RaiseAndSetIfChanged(ref _email, value); Edited(); } }
    public string Subject { get => _subject; set { this.RaiseAndSetIfChanged(ref _subject, value); Edited(); } }
    public string Message { get => _message; set { this.RaiseAndSetIfChanged(ref _message, value); Edited(); } }
    public string Latitude { get => _latitude; set { this.RaiseAndSetIfChanged(ref _latitude, value); Edited(); } }
    public string Longitude { get => _longitude; set { this.RaiseAndSetIfChanged(ref _longitude, value); Edited(); } }
    public string Name { get => _name; set { this.RaiseAndSetIfChanged(ref _name, value); Edited(); } }
    public string Organization { get => _organization; set { this.RaiseAndSetIfChanged(ref _organization, value); Edited(); } }
    public string Website { get => _website; set { this.RaiseAndSetIfChanged(ref _website, value); Edited(); } }
    public string Text { get => _text; set { this.RaiseAndSetIfChanged(ref _text, value); Edited(); } }
    public string Language { get => _language; set { this.RaiseAndSetIfChanged(ref _language, value); Edited(); } }
    public string Ssid { get => _ssid; set { this.RaiseAndSetIfChanged(ref _ssid, value); Edited(); } }

    public NdefWifiAuth WifiAuth
    {
        get => _wifiAuth;
        set
        {
            this.RaiseAndSetIfChanged(ref _wifiAuth, value);
            this.RaisePropertyChanged(nameof(HasWifiKey));
            Edited();
        }
    }

    public bool HasWifiKey => _wifiAuth != NdefWifiAuth.Open;
    public string WifiKey { get => _wifiKey; set { this.RaiseAndSetIfChanged(ref _wifiKey, value); Edited(); } }
    public string Package { get => _package; set { this.RaiseAndSetIfChanged(ref _package, value); Edited(); } }
    public string MimeType { get => _mimeType; set { this.RaiseAndSetIfChanged(ref _mimeType, value); Edited(); } }
    public string MimeContent { get => _mimeContent; set { this.RaiseAndSetIfChanged(ref _mimeContent, value); Edited(); } }
    public NdefTnf RawTnf { get => _rawTnf; set { this.RaiseAndSetIfChanged(ref _rawTnf, value); Edited(); } }
    public string RawType { get => _rawType; set { this.RaiseAndSetIfChanged(ref _rawType, value); Edited(); } }
    public string RawPayload { get => _rawPayload; set { this.RaiseAndSetIfChanged(ref _rawPayload, value); Edited(); } }

    /// <summary>What is wrong with this record's fields; null when it builds.</summary>
    public string? Error
    {
        get;
        private set => this.RaiseAndSetIfChanged(ref field, value);
    }

    private void Edited()
    {
        _modified = true;
        changed();
    }

    /// <summary>
    /// The record as edited; a record from the card that was not touched comes back byte for byte.
    /// Throws <see cref="FormatException"/> (also kept in <see cref="Error"/>) when a field is invalid.
    /// </summary>
    public NdefRecord Build()
    {
        if (TryBuild(out var record)) return record;
        throw new FormatException(Error);
    }

    /// <summary>Builds a record for live editing, reporting incomplete fields through <see cref="Error"/>.</summary>
    public bool TryBuild([NotNullWhen(true)] out NdefRecord? record)
    {
        if (!_modified && original is not null)
        {
            Error = null;
            record = original;
            return true;
        }
        Error = Create(out record);
        if (record is null) return false;
        record = record with { Id = _id };
        return true;
    }

    /// <summary>The phone number typed: digits, with an optional leading + and spacing for reading.</summary>
    private string? Number()
    {
        var number = _phone.Trim();
        if (number.Length == 0 || !number.Any(char.IsAsciiDigit)
            || number.Any(c => !char.IsAsciiDigit(c) && c is not ('+' or ' ' or '-' or '(' or ')' or '.' or '*' or '#')))
            return null;
        return number;
    }

    private static string Coordinate(double degrees) => degrees.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private string? Create(out NdefRecord? record)
    {
        record = null;
        switch (_kind)
        {
            case NdefRecordKind.Link:
                if (string.IsNullOrWhiteSpace(_uri) || _uri.Trim() is "https://" or "http://")
                    return Strings.Ndef_EnterLink;
                record = Ndef.Uri(_uri.Trim());
                break;
            case NdefRecordKind.Phone:
                if (Number() is not { } phone) return Strings.Ndef_EnterPhone;
                record = Ndef.Uri(NdefUris.Phone(phone));
                break;
            case NdefRecordKind.Email:
                if (!_email.Contains('@') || _email.Trim().Contains(' ')) return Strings.Ndef_EnterEmail;
                record = Ndef.Uri(NdefUris.Email(new NdefEmail(_email.Trim(), _subject, _message)));
                break;
            case NdefRecordKind.Sms:
                if (Number() is not { } smsNumber) return Strings.Ndef_EnterPhone;
                record = Ndef.Uri(NdefUris.Sms(new NdefSms(smsNumber, _message)));
                break;
            case NdefRecordKind.Geo:
                if (!NdefUris.TryCoordinate(_latitude, 90, out var lat))
                    return Strings.Ndef_EnterLatitude;
                if (!NdefUris.TryCoordinate(_longitude, 180, out var lon))
                    return Strings.Ndef_EnterLongitude;
                record = Ndef.Uri(NdefUris.Geo(new NdefGeo(lat, lon)));
                break;
            case NdefRecordKind.Contact:
                if (string.IsNullOrWhiteSpace(_name)) return Strings.Ndef_EnterContactName;
                if (_email.Trim() is { Length: > 0 } address && !address.Contains('@'))
                    return Strings.Ndef_EnterEmailOrEmpty;
                record = Ndef.Mime(NdefVCard.MimeType, new NdefVCard(
                    _name.Trim(), _phone.Trim(), _email.Trim(), _organization.Trim(), _website.Trim()).ToBytes());
                break;
            case NdefRecordKind.Text:
                record = Ndef.TryCreateText(_text, _language);
                if (record is null) return Strings.Ndef_LangTooLong;
                break;
            case NdefRecordKind.Wifi:
                if (_ssid.Length == 0) return Strings.Ndef_EnterSsid;
                if (Encoding.UTF8.GetByteCount(_ssid) > 32) return Strings.Ndef_SsidTooLong;
                if (HasWifiKey && _wifiKey.Length is < 8 or > 63)
                    return Strings.Ndef_WpaLength;
                record = Ndef.Wifi(new NdefWifi(_ssid, _wifiAuth, HasWifiKey ? _wifiKey : string.Empty));
                break;
            case NdefRecordKind.AndroidApp:
                if (string.IsNullOrWhiteSpace(_package) || !_package.Contains('.'))
                    return Strings.Ndef_EnterPackage;
                record = Ndef.AndroidApp(_package);
                break;
            case NdefRecordKind.Mime:
                if (!_mimeType.Contains('/') || _mimeType.Any(c => c > 0x7E || char.IsWhiteSpace(c)))
                    return Strings.Ndef_EnterMime;
                record = Ndef.Mime(_mimeType, Encoding.UTF8.GetBytes(_mimeContent));
                break;
            default:
                if (!Hex.TryParse(_rawPayload, out var payload)) return Strings.Ndef_PayloadHex;
                if (_rawTnf == NdefTnf.Empty && (_rawType.Length > 0 || payload.Length > 0))
                    return Strings.Ndef_EmptyRecord;
                if (_rawTnf is not (NdefTnf.Empty or NdefTnf.Unknown) && _rawType.Length == 0)
                    return Strings.Ndef_EnterType;
                record = new NdefRecord(_rawTnf, Encoding.UTF8.GetBytes(_rawType), [], payload);
                break;
        }
        return null;
    }
}
