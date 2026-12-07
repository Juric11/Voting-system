using System.Globalization;
using System.Text;
using ExcelDataReader;

namespace StiElection;

internal static class CandidateWorkbook
{
    internal sealed record Entry(int Row, string Name, string Position, string GroupDescription, int BallotNumber);

    public static List<Entry> Read(Stream stream)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using var reader = ExcelReaderFactory.CreateReader(stream);
        if (!reader.Read()) throw new InvalidOperationException("The candidate workbook is empty.");

        var headers = Enumerable.Range(0, reader.FieldCount)
            .Select(index => ReadCell(reader, index)).ToList();
        int Column(string header) => headers.FindIndex(value => value.Equals(header, StringComparison.OrdinalIgnoreCase));
        var nameColumn = Column("Student name or number");
        var positionColumn = Column("Position");
        var groupColumn = Column("Group / description");
        var numberColumn = Column("Ballot number");
        if (nameColumn < 0 || positionColumn < 0)
            throw new InvalidOperationException("Use the candidate template with Student name or number and Position in the first row.");

        var entries = new List<Entry>();
        for (var row = 2; reader.Read(); row++)
        {
            var name = ReadCell(reader, nameColumn);
            var position = ReadCell(reader, positionColumn);
            var group = ReadCell(reader, groupColumn);
            var number = ReadCell(reader, numberColumn);
            if (name.Length == 0 && position.Length == 0 && group.Length == 0 && number.Length == 0) continue;
            if (name.Length == 0 || position.Length == 0)
                throw new InvalidOperationException($"Row {row}: enter a student name or number and a position.");
            if (group.Length > 200)
                throw new InvalidOperationException($"Row {row}: use up to 200 characters for the group or description.");
            var ballotNumber = 0;
            if (number.Length > 0 && (!int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out ballotNumber) || ballotNumber < 0))
                throw new InvalidOperationException($"Row {row}: enter a whole ballot number of zero or more.");
            entries.Add(new Entry(row, name, position, group, ballotNumber));
        }
        if (entries.Count == 0) throw new InvalidOperationException("Enter at least one candidate in the workbook.");
        return entries;
    }

    private static string ReadCell(IExcelDataReader reader, int column) =>
        column < 0 ? "" : Convert.ToString(reader.GetValue(column), CultureInfo.InvariantCulture)?.Trim() ?? "";
}
