using ChameLab.Plugins;

namespace ChameLab.Cli;

public sealed partial class CliSession
{
    private async Task EmrtdAsync(CliArguments args, bool dump, CancellationToken ct)
    {
        var directory = FilePath(args.Text("dir", "."));
        var images = args.Flag("images");
        var access = EmrtdCredentials(args);
        var protocol = args.Flag("bac") ? EmrtdProtocol.Bac : args.Flag("pace") ? EmrtdProtocol.Pace : EmrtdProtocol.Auto;
        EmrtdDocument document;
        if (!dump && args.Has("dir"))
        {
            if (access != null || protocol != EmrtdProtocol.Auto)
                throw new ArgumentException("Offline info accepts --dir and optionally --images.");
            var files = new Dictionary<string, byte[]>
            {
                ["EF_DG1"] = await ReadEmrtdFileAsync(Path.Combine(directory, "EF_DG1.bin"), ct),
            };
            var dg2 = Path.Combine(directory, "EF_DG2.bin");
            if (images && File.Exists(dg2)) files["EF_DG2"] = await ReadEmrtdFileAsync(dg2, ct);
            var sod = Path.Combine(directory, "EF_SOD.bin");
            if (File.Exists(sod)) files["EF_SOD"] = await ReadEmrtdFileAsync(sod, ct);
            document = EmrtdDocument.Parse("Offline", files);
        }
        else
        {
            document = await Client.RunIso14443SessionAsync(
                session => new EmrtdReader(session, ct).ReadAsync(access, protocol, images, dump), ct: ct);
        }
        if (dump)
        {
            await SaveEmrtdAsync(directory, document, ct);
            Print($"EF.SOD hashes: {document.Hashes}");
            return;
        }
        var message = $"Access: {document.Authentication}\nEF.SOD hashes: {document.Hashes}\n" +
            $"Document number: {document.Number}\nSurname: {document.Surname}\nGiven names: {document.GivenNames}\n" +
            $"Issuer: {document.Issuer}\nNationality: {document.Nationality}\nDate of birth: {document.Birth}\n" +
            $"Expiration: {document.Expiry}\nSex: {document.Sex}";
        Print(message);
        if (!images) return;
        if (document.Portrait is not { } image)
        {
            Print("No portrait available.");
            return;
        }

        PluginImage.Validate(image);
        if (Host.PluginDialogs is { } dialogs)
            await dialogs.ShowAsync(new(PluginDialogKind.Message, "hf emrtd info", "eMRTD", message) { Image = image }, ct);
        else await Host.ShowImageAsync(image, ct);
    }

    private static EmrtdAccess? EmrtdCredentials(CliArguments args)
    {
        var fields = args.Has("doc") || args.Has("date") || args.Has("expiry");
        if (args.Has("can"))
        {
            if (args.Flag("bac") || fields || args.Has("mrz"))
                throw new ArgumentException("Use --can with PACE only, without MRZ fields.");
            return EmrtdAccess.FromCan(args.Text("can"));
        }
        if (args.Has("mrz"))
        {
            if (fields) throw new ArgumentException("Use either --mrz or -n, -d and -e.");
            return EmrtdAccess.FromLine(args.Text("mrz"));
        }
        if (fields) return EmrtdAccess.FromMrz(args.Text("doc"), args.Text("date"), args.Text("expiry"));
        if (args.Flag("pace") || args.Flag("bac"))
            throw new ArgumentException("Supply MRZ data or a CAN for PACE.");
        return null;
    }

    private static async Task<byte[]> ReadEmrtdFileAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        if (stream.Length is <= 0 or > PluginImage.MaxBytes) throw new InvalidDataException("Invalid eMRTD file size.");
        var data = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(data, ct);
        return data;
    }

    private async Task SaveEmrtdAsync(string directory, EmrtdDocument document, CancellationToken ct)
    {
        var files = document.Files.ToDictionary(pair => pair.Key + ".bin", pair => pair.Value);
        if (document.Portrait is { } image)
        {
            var suffix = PluginImage.Validate(image).Jpeg2000 ? ".jp2" : ".jpg";
            files.Add("EF_DG2" + suffix, image);
        }
        Directory.CreateDirectory(directory);
        foreach (var name in files.Keys)
            if (File.Exists(Path.Combine(directory, name))) throw new IOException($"eMRTD file already exists: {name}");
        foreach (var (name, data) in files)
        {
            var path = Path.Combine(directory, name);
            await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await stream.WriteAsync(data, ct);
            Print(path);
        }
    }
}
