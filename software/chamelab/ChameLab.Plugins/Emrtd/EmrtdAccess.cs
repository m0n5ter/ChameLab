using System.Text;
using Org.BouncyCastle.Security;

namespace ChameLab.Plugins;

internal sealed record EmrtdAccess(byte Reference, byte[] Password)
{
    public static EmrtdAccess FromCan(string can)
    {
        if (can.Length is < 1 or > 14 || !can.All(char.IsAsciiDigit))
            throw new ArgumentException("Enter the card access number (CAN) as 1 to 14 digits.");
        return new(2, Encoding.ASCII.GetBytes(can));
    }

    public static EmrtdAccess FromMrz(string number, string birth, string expiry)
    {
        number = number.Trim().ToUpperInvariant();
        if (number.Length is < 1 or > 9 || number.All(c => c == '<')
            || !number.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c == '<'))
            throw new ArgumentException("Enter the document number from the MRZ (up to nine characters).");
        if (!DateValid(birth)) throw new ArgumentException("Check the date of birth (YYMMDD).");
        if (!DateValid(expiry)) throw new ArgumentException("Check the expiration date (YYMMDD).");
        var information = Checked(number.PadRight(9, '<')) + Checked(birth) + Checked(expiry);
        return new(1, DigestUtilities.CalculateDigest("SHA-1", Encoding.ASCII.GetBytes(information)));
    }

    public static EmrtdAccess FromLine(string line)
    {
        line = line.Trim().ToUpperInvariant();
        if (line.Length != 44 || !line.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c == '<'))
            throw new ArgumentException("Enter all 44 characters of the second MRZ line, including <.");
        if (Checked(line[..9]) != line[..10]) throw new ArgumentException("Check the document number in the MRZ (positions 1-10).");
        if (Checked(line[13..19]) != line[13..20]) throw new ArgumentException("Check the date of birth in the MRZ (positions 14-20).");
        if (Checked(line[21..27]) != line[21..28]) throw new ArgumentException("Check the expiration date in the MRZ (positions 22-28).");
        return FromMrz(line[..9], line[13..19], line[21..27]);
    }

    private static bool DateValid(string value)
    {
        if (value.Length != 6 || !value.All(char.IsAsciiDigit)) return false;
        var year = 2000 + int.Parse(value[..2]);
        var month = int.Parse(value[2..4]);
        var day = int.Parse(value[4..]);
        return month is >= 1 and <= 12 && day > 0 && day <= DateTime.DaysInMonth(year, month);
    }

    private static string Checked(string field)
    {
        int[] weights = [7, 3, 1];
        var sum = 0;
        for (var i = 0; i < field.Length; i++)
        {
            var c = field[i];
            var value = c == '<' ? 0 : char.IsAsciiDigit(c) ? c - '0' : c - 'A' + 10;
            sum += value * weights[i % 3];
        }
        return field + (sum % 10);
    }
}
