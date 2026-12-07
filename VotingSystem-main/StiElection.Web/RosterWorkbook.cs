using System.Globalization;
using System.Text;
using ExcelDataReader;

namespace StiElection;

internal sealed record RosterStudent(string Id, string Name, string VotingSection, int? GradeLevel,
    string ClassSection, string ShsStrand, string? Division);

internal static class RosterWorkbook
{
    public static (List<RosterStudent> Students, int Duplicates, List<string> Errors) Validate(IEnumerable<string> paths) =>
        Validate(paths.Select(path => (Name: Path.GetFileName(path), OpenRead: (Func<Stream>)(() => File.OpenRead(path)))));

    public static (List<RosterStudent> Students, int Duplicates, List<string> Errors) Validate(
        IEnumerable<(string Name, Func<Stream> OpenRead)> workbooks)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var students = new Dictionary<string, RosterStudent>(StringComparer.OrdinalIgnoreCase);
        var errors = new List<string>();
        var duplicates = 0;
        foreach (var workbook in workbooks)
        {
            using var stream = workbook.OpenRead();
            using var reader = ExcelReaderFactory.CreateReader(stream);
            do
            {
                var source = $"{workbook.Name} / {reader.Name}";
                if (!reader.Read()) continue;
                var headers = Enumerable.Range(0, reader.FieldCount)
                    .Select(index => Normalize(reader.GetValue(index))).ToArray();
                var id = Array.FindIndex(headers, header => header is "STUDENTID" or "STUDENTNUMBER" or "STUDENTNO");
                var name = Array.FindIndex(headers, header => header is "NAME" or "FULLNAME" or "STUDENTNAME");
                var program = Array.FindIndex(headers, header => header is "PROGRAM" or "COURSE");
                var level = Array.FindIndex(headers, header => header is "LEVEL" or "GRADELEVEL" or "YEARLEVEL" or "GRADE" or "YEAR");
                var section = Array.FindIndex(headers, header => header is "SECTION" or "CLASSSECTION");
                var strand = Array.FindIndex(headers, header => header is "STRAND" or "SHSSTRAND");
                var division = Array.FindIndex(headers, header => header is "DIVISION" or "VOTINGDIVISION");
                if (id < 0 || name < 0 || (program < 0 && level < 0 && strand < 0))
                {
                    errors.Add($"{source}: expected Student ID, Name, and Program or Level headers.");
                    continue;
                }

                var row = 1;
                while (reader.Read())
                {
                    row++;
                    var studentId = ReadId(reader, id);
                    var studentName = ReadText(reader, name);
                    var studentProgram = ReadText(reader, program);
                    var studentLevel = ReadText(reader, level);
                    var classSection = ReadText(reader, section);
                    var shsStrand = ReadText(reader, strand).ToUpperInvariant();
                    var reportedDivision = ReadText(reader,division);
                    if (string.IsNullOrEmpty(studentId) && studentName.Length == 0 &&
                        studentProgram.Length == 0 && studentLevel.Length == 0 && classSection.Length == 0 &&
                        shsStrand.Length == 0 && reportedDivision.Length == 0 && reader.IsDBNull(id))
                        continue;
                    var studentDivision = Normalize(reportedDivision) switch
                    {
                        "" => null,
                        "JHS" or "JUNIORHIGHSCHOOL" => "JHS",
                        "SHS" or "SENIORHIGHSCHOOL" => "SHS",
                        "COLLEGE" => "COLLEGE",
                        _ => ""
                    };
                    if (studentDivision=="" || (division>=0 && studentDivision is null))
                    {
                        errors.Add($"{source}, row {row}: enter JHS, SHS, or College in the Division column.");
                        continue;
                    }
                    var grade = GradeNumber(studentLevel);
                    if (shsStrand.Length == 0 && grade is 11 or 12 && IsShsStrand(studentProgram))
                        shsStrand = studentProgram.ToUpperInvariant();
                    var votingProgram = shsStrand.Length == 0 ? studentProgram : shsStrand;
                    var votingSection = string.Join(" ", new[] { votingProgram, studentLevel }.Where(value => value.Length != 0));
                    if (string.IsNullOrEmpty(studentId) || studentId.Length > 50 || studentName.Length is 0 or > 100 ||
                        votingSection.Length is 0 or > 80 || classSection.Length > 80 || shsStrand.Length > 30)
                    {
                        errors.Add($"{source}, row {row}: invalid or missing student ID, name, or program/level.");
                        continue;
                    }

                    var student = new RosterStudent(studentId, studentName, votingSection, grade, classSection, shsStrand, studentDivision);
                    if (students.TryAdd(studentId, student)) continue;
                    if (students[studentId] == (student with { Id = students[studentId].Id }))
                        duplicates++;
                    else
                        errors.Add($"{source}, row {row}: conflicting details for a student ID already present.");
                }
            } while (reader.NextResult());
        }
        return (students.Values.ToList(), duplicates, errors);
    }

    private static int? GradeNumber(string value)
    {
        if (value.StartsWith("Grade ", StringComparison.OrdinalIgnoreCase)) value = value[6..].Trim();
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var grade) && grade is >= 7 and <= 12
            ? grade : null;
    }

    private static bool IsShsStrand(string program) => program.ToUpperInvariant() is
        "ABM" or "ASSH" or "BE" or "HUMSS" or "ICT" or "MAWD" or "ITMAWD" or "STEM" or "GAS" or "TVL";

    private static string Normalize(object? value) =>
        string.Concat((value?.ToString() ?? "").Where(char.IsLetterOrDigit)).ToUpperInvariant();

    private static string ReadText(IExcelDataReader reader, int column) =>
        column < 0 ? "" : Convert.ToString(reader.GetValue(column), CultureInfo.InvariantCulture)?.Trim() ?? "";

    private static string? ReadId(IExcelDataReader reader, int column)
    {
        if (reader.GetValue(column) is string text) return text.Trim();
        if (reader.GetValue(column) is not double number || number < 0 ||
            number >= 1e15 || number != Math.Truncate(number)) return null;
        var format = reader.GetNumberFormatString(column);
        return number.ToString(format is { Length: > 0 and <= 50 } && format.All(character => character == '0')
            ? format : "0", CultureInfo.InvariantCulture);
    }
}
