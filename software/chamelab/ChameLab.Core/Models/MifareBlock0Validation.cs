using System;
using System.Collections.Generic;
using System.Linq;
using ChameLab.Localization;

namespace ChameLab.Models;

/// <summary>How risky a detected MIFARE Classic block 0 issue is for the physical target tag.</summary>
public enum MifareBlock0IssueSeverity
{
    Warning,
    Critical,
}

/// <summary>Categories of structural mismatches or anti-collision errors found in block 0 before writing.</summary>
public enum MifareBlock0IssueKind
{
    UidLengthMismatch,
    InvalidBcc,
    InvalidSakCascade,
    InvalidAtqa,
    SakAtqaChanged,
}

/// <summary>One problem found while validating a planned MIFARE Classic block 0 against a physical target.</summary>
public sealed record MifareBlock0Issue(
    MifareBlock0IssueKind Kind,
    MifareBlock0IssueSeverity Severity,
    string Message);

/// <summary>Result of validating a MIFARE Classic block 0 payload before writing it to a physical tag.</summary>
public sealed class MifareBlock0ValidationResult(IReadOnlyList<MifareBlock0Issue> issues)
{
    public static MifareBlock0ValidationResult Valid { get; } = new([]);

    public IReadOnlyList<MifareBlock0Issue> Issues { get; } = issues;
    public bool HasIssues => Issues.Count > 0;
    public bool HasCritical => Issues.Any(i => i.Severity == MifareBlock0IssueSeverity.Critical);

    public string FormatSummary() => string.Join("\n", Issues.Select(i => i.Message));
}

/// <summary>
/// Validates a planned MIFARE Classic block 0 against the physical target tag's ISO 14443-3A identity
/// before writing, to catch UID length mismatches, bad BCC/SAK/ATQA bytes, and SAK/ATQA changes that
/// can make magic cards (especially Gen2 / CUID) unresponsive to standard readers.
/// </summary>
public static class MifareBlock0Validation
{
    public static MifareBlock0ValidationResult Validate(
        ReadOnlySpan<byte> block0,
        ReadOnlySpan<byte> sourceUid,
        ReadOnlySpan<byte> targetUid,
        ReadOnlySpan<byte> targetAtqa,
        byte targetSak)
    {
        if (block0.Length != 16 || targetUid.Length is not (4 or 7 or 10))
            return MifareBlock0ValidationResult.Valid;

        var sourceUidLength = ResolveSourceUidLength(block0, sourceUid, targetUid.Length);
        if (sourceUidLength != targetUid.Length)
        {
            return new MifareBlock0ValidationResult([
                new MifareBlock0Issue(
                    MifareBlock0IssueKind.UidLengthMismatch,
                    MifareBlock0IssueSeverity.Critical,
                    string.Format(Strings.Write_Block0UidLengthMismatch, sourceUidLength, targetUid.Length)),
            ]);
        }

        // Only 4-byte MIFARE Classic cards store BCC/SAK/ATQA at fixed block 0 offsets (bytes 4..7).
        // 7-byte and 10-byte cards (such as NXP EV1) may hold arbitrary manufacturer/fab data after the UID.
        if (targetUid.Length != 4)
            return MifareBlock0ValidationResult.Valid;

        var issues = new List<MifareBlock0Issue>();

        var expectedBcc = (byte)(block0[0] ^ block0[1] ^ block0[2] ^ block0[3]);
        if (block0[4] != expectedBcc)
        {
            issues.Add(new MifareBlock0Issue(
                MifareBlock0IssueKind.InvalidBcc,
                MifareBlock0IssueSeverity.Critical,
                string.Format(Strings.Write_Block0InvalidBcc, block0[4].ToString("X2"), expectedBcc.ToString("X2"))));
        }

        var sak = block0[5];
        var sakCascade = (sak & 0x04) != 0;
        if (sakCascade)
        {
            issues.Add(new MifareBlock0Issue(
                MifareBlock0IssueKind.InvalidSakCascade,
                MifareBlock0IssueSeverity.Critical,
                string.Format(Strings.Write_Block0InvalidSakCascade, sak.ToString("X2"))));
        }

        var atqa = block0.Slice(6, 2);
        var atqaChanged = targetAtqa.Length == 2 && (atqa[0] != targetAtqa[0] || atqa[1] != targetAtqa[1]);
        var atqaAllZero = atqa[0] == 0 && atqa[1] == 0;
        var atqaNoAntiColl = (atqa[0] & 0x1F) == 0;
        var atqaWrongUidSize = (atqa[0] & 0xC0) != 0x00;
        var invalidAtqa = (atqaAllZero || atqaNoAntiColl || atqaWrongUidSize)
            && (targetAtqa.Length != 2 || atqaChanged);
        if (invalidAtqa)
        {
            issues.Add(new MifareBlock0Issue(
                MifareBlock0IssueKind.InvalidAtqa,
                MifareBlock0IssueSeverity.Critical,
                string.Format(Strings.Write_Block0InvalidAtqa, FormatAtqa(atqa))));
        }

        if (!sakCascade && !invalidAtqa && (sak != targetSak || atqaChanged))
        {
            var currentAtqa = targetAtqa.Length == 2 ? FormatAtqa(targetAtqa) : "--";
            issues.Add(new MifareBlock0Issue(
                MifareBlock0IssueKind.SakAtqaChanged,
                MifareBlock0IssueSeverity.Warning,
                string.Format(Strings.Write_Block0SakAtqaChanged,
                    targetSak.ToString("X2"), currentAtqa, sak.ToString("X2"), FormatAtqa(atqa))));
        }

        return issues.Count == 0 ? MifareBlock0ValidationResult.Valid : new MifareBlock0ValidationResult(issues);
    }

    private static int ResolveSourceUidLength(ReadOnlySpan<byte> block0, ReadOnlySpan<byte> sourceUid, int targetUidLength)
    {
        if (sourceUid.Length is 4 or 7 or 10)
            return sourceUid.Length;

        var bccOk = (block0[0] ^ block0[1] ^ block0[2] ^ block0[3]) == block0[4];
        var looks4 = bccOk && (block0[6] & 0xC0) == 0x00 && (block0[6] & 0x1F) != 0 && (block0[5] & 0x04) == 0;
        var looks7 = (block0[8] & 0xC0) == 0x40 && block0[9] == 0x00 && (block0[7] & 0x04) == 0;
        var looks10 = (block0[11] & 0xC0) == 0x80 && block0[12] == 0x00 && (block0[10] & 0x04) == 0;

        if (targetUidLength == 4)
        {
            if ((!bccOk || (block0[6] & 0xC0) != 0x00) && looks7) return 7;
            if ((!bccOk || (block0[6] & 0xC0) != 0x00) && looks10) return 10;
            return 4;
        }
        if (targetUidLength == 7)
        {
            if (looks4 && !looks7) return 4;
            if (looks10 && !looks7) return 10;
            return 7;
        }
        if (looks4 && !looks10) return 4;
        if (looks7 && !looks10) return 7;
        return 10;
    }

    /// <summary>Formats wire-order (LSB-first) ATQA bytes in ISO 14443-A display order (MSB first, e.g. "00 04").</summary>
    public static string FormatAtqa(ReadOnlySpan<byte> atqa) =>
        atqa.Length == 2 ? $"{atqa[1]:X2} {atqa[0]:X2}" : Hex.Spaced(atqa.ToArray());
}
