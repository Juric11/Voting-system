 using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace StiElection;

public class Db
{
    public string ElectionTrack { get; set; } = "primary";
    public Guid ElectionSeriesId { get; set; }
    public DateTime SeriesCreatedAt { get; set; }
    public Guid ElectionId { get; set; }
    public List<Candidate> Candidates { get; set; } = new();
    public List<Voter> Voters { get; set; } = new();
    public List<Vote> Votes { get; set; } = new();
    public List<Position> Positions { get; set; } = new();
    public ElectionInfo Election { get; set; } = new();
    public List<ArchivedElection> Archive { get; set; } = new();
    public bool Open { get; set; }
    public bool HasOpened { get; set; }
}
public class Candidate { public string Id { get; set; } = ""; public string Pos { get; set; } = ""; public string Name { get; set; } = ""; public int Av { get; set; } public string Photo { get; set; } = ""; public string GroupDescription { get; set; } = ""; }
public class Voter { public string Id { get; set; } = ""; public string Name { get; set; } = ""; public string Last { get; set; } = ""; public string First { get; set; } = ""; public string Middle { get; set; } = ""; public string Suffix { get; set; } = ""; public string Pin { get; set; } = ""; public byte[]? PinSalt { get; set; } public byte[]? PinHash { get; set; } public string Section { get; set; } = ""; public string? VotingProgramCode { get; set; } public string? VotingDivision { get; set; } public int? GradeLevel { get; set; } public int? CollegeYearLevel { get; set; } public string Status { get; set; } = "Active"; public bool Voted { get; set; } }
public class Vote { public Guid BallotId { get; set; } public string Voter { get; set; } = ""; public string Pos { get; set; } = ""; public string Cand { get; set; } = ""; }
public class Position { public string Id { get; set; } = ""; public string Title { get; set; } = ""; public string Description { get; set; } = ""; public string Program { get; set; } = ""; public int? MaxSelections { get; set; } public int? YearLevel { get; set; } public bool ShowInWorkspace { get; set; } }
public class ElectionInfo
{
    public string Type { get; set; } = "Student Council";
    public string Term { get; set; } = "2026-2027";
    public string Start { get; set; } = "";
    public string End { get; set; } = "";
    public string StartTime { get; set; } = "";
    public string EndTime { get; set; } = "";
    public string VoterAudience { get; set; } = "ALL";
}

public class ArchivedElection { public Guid ElectionSeriesId { get; set; } public string VoterAudience { get; set; } = ""; public string ElectionTrack { get; set; } = "primary"; public bool Published { get; set; } public string Id { get; set; } = ""; public Guid ElectionId { get; set; } public string Type { get; set; } = ""; public string Term { get; set; } = ""; public string Start { get; set; } = ""; public string End { get; set; } = ""; public bool On { get; set; } public int Eligible { get; set; } public int Voted { get; set; } public string ArchivedAt { get; set; } = ""; public List<ArchivedResult> Results { get; set; } = new(); public Snapshot? Snapshot { get; set; } }
public class ArchivedResult { public string Position { get; set; } = ""; public string Program { get; set; } = ""; public List<ResultEntry> Candidates { get; set; } = new(); }
public class ResultEntry { public string Name { get; set; } = ""; public int Votes { get; set; } }
public class Snapshot { public Guid ElectionId { get; set; } public List<Candidate> Candidates { get; set; } = new(); public List<Voter> Voters { get; set; } = new(); public List<Vote> Votes { get; set; } = new(); public List<Position> Positions { get; set; } = new(); public ElectionInfo Election { get; set; } = new(); public bool Open { get; set; } public bool? HasOpened { get; set; } }

public static class AppPaths
{
    public static string Root { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "StiElection");
    public static string DataFile => Path.Combine(Root, "election2.json");
}

public class Store
{
    private readonly SqlElectionRepository _sql = new();
    public static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
    public string? LastLoadWarning { get; private set; }
    public void Save(Db db, bool requireEditableBallot = false, bool updateRoster = false) => _sql.Save(db, requireEditableBallot, updateRoster);
    public List<ArchivedElection> ReadArchives() => _sql.ReadArchives();
    public List<ArchivedResult> ReadArchivedResults(string id) => _sql.ReadArchivedResults(id);
    public Snapshot? ReadArchiveSnapshot(string id) => _sql.ReadArchiveSnapshot(id);
    public void RestoreArchive(Guid currentElectionId, Db restored, string archiveId) => _sql.RestoreArchive(currentElectionId, restored, archiveId);
    public void PublishArchive(string id, string administrator) => _sql.PublishArchive(id, administrator);
    public PublishedElection? GetPublishedElection(string id) => _sql.GetPublishedElection(id);
    public void UpdateSettings(Db db, ElectionInfo settings, bool open) => _sql.UpdateSettings(db, settings, open);
    public Db LoadOrSeed() { var db = _sql.LoadOrSeed(); LastLoadWarning = Logic.LastVoterImportSummary; return db; }
    public Dictionary<Guid,Db> LoadCurrentElections() => _sql.LoadCurrentElections();
    public Db CreateElectionTrack(string track, ElectionInfo settings) => _sql.CreateElectionTrack(track, settings);
    public bool AuthenticateStudent(string id, string pin) => _sql.AuthenticateStudent(id, pin);
    public VoterCodeSession? FindVoterByCode(Guid id, string code, out bool alreadyUsed) =>
        _sql.FindVoterByCode(id, code, out alreadyUsed);
    public List<Guid> FindElectionsForVotingCode(string code) => _sql.FindElectionsForVotingCode(code);
    public bool? GetVotingCodeUse(Guid id, VoterCodeSession access) => _sql.GetVotingCodeUse(id, access);
    public int GenerateVotingCodes(Guid id) => _sql.GenerateVotingCodes(id);
    public bool HasGeneratedVotingCodes(Guid id) => _sql.HasGeneratedVotingCodes(id);
    public void ReissueVotingCode(Guid id, string student) => _sql.ReissueVotingCode(id, student);
    public List<VotingCodeRecord> GetVotingCodes(Guid id) => _sql.GetVotingCodes(id);
    public bool AuthenticateAdministrator(string id, string password) => _sql.AuthenticateAdministrator(id, password);
    public bool ChangeAdministratorPassword(string id,string currentPassword,string newPassword) =>
        _sql.ChangeAdministratorPassword(id,currentPassword,newPassword);
    public int AdministratorCount() => _sql.AdministratorCount();
    public void CreateAdministrator(string id, string password) => _sql.CreateAdministrator(id, password);
    public Guid SubmitBallot(Guid id, VoterCodeSession access, IReadOnlyDictionary<string,string[]> choices) => _sql.SubmitBallot(id, access, choices);
    public int GetCurrentVoteCount(Guid id) => _sql.GetCurrentVoteCount(id);
    public void AddCandidate(Guid id, Candidate candidate, Position? newPosition) => _sql.AddCandidate(id, candidate, newPosition);
    public List<string> ReadElectionParties(Guid id) => _sql.ReadElectionParties(id);
    public void AddElectionParty(Guid id,string name) => _sql.AddElectionParty(id,name);
    public void RemoveElectionParty(Guid id,string name) => _sql.RemoveElectionParty(id,name);
    public void ImportCandidates(Guid id, IReadOnlyList<Candidate> candidates) => _sql.ImportCandidates(id, candidates);
    public void DeleteCandidate(Guid id, string candidate) => _sql.DeleteCandidate(id, candidate);
    public void DeleteCandidatesForPosition(Guid id, string positionTitle) => _sql.DeleteCandidatesForPosition(id, positionTitle);
    public void DeleteVoter(Guid id, string studentId) => _sql.DeleteVoter(id, studentId);
    public void GraduateVoters(Guid id,IReadOnlyCollection<string> studentIds) => _sql.GraduateVoters(id,studentIds);
    public void HidePosition(Guid id, string position) => _sql.HidePosition(id, position);
    public void DeleteArchive(string id) => _sql.DeleteArchive(id);
    public void DeleteElection(Guid id) => _sql.DeleteElection(id);
    public List<ElectionResultRecord> GetResults(Guid id) => _sql.GetResults(id);
    public ElectionTurnout GetTurnout(Guid id) => _sql.GetTurnout(id);
    public List<SchoolTurnout> GetSchoolTurnout(Guid id, bool byGrade) => _sql.GetSchoolTurnout(id, byGrade);
    public HashSet<string> GetEligiblePositionIds(Guid id, string section) => _sql.GetEligiblePositionIds(id, section);
    public Dictionary<string,int> GetPositionElectorates(Guid id) => _sql.GetPositionElectorates(id);
    public int CountEligiblePositionVoters(Guid id,string scope,int? yearLevel) => _sql.CountEligiblePositionVoters(id,scope,yearLevel);
    public void RefreshVotingData(Db db) => _sql.RefreshVotingData(db);
    public Voter? LoadVoter(Guid electionId, string studentId) => _sql.LoadVoter(electionId, studentId);
    internal int ImportSchoolRoster(Guid electionId, IReadOnlyCollection<RosterStudent> students) => _sql.ImportSchoolRoster(students, electionId);
    internal void AddVoter(Guid id,Voter voter) => _sql.AddVoter(id,voter);
    public List<Voter> ReadVoters(Guid electionId) => _sql.ReadVoters(electionId);
    public void ArchiveAndStartNext(Db db, ElectionInfo nextElection, string candidateOption, bool automaticArchive) =>
        _sql.ArchiveAndStartNext(db, nextElection, candidateOption, automaticArchive);
    public void StartNewRound(Db db) => _sql.ArchiveAndStartNext(db, null, "fresh", automaticArchive: false);
    internal static void Normalize(Db db) { db.Candidates ??= new(); db.Voters ??= new(); db.Votes ??= new(); db.Positions ??= new(); db.Archive ??= new(); db.Election ??= new(); foreach (var a in db.Archive) a.Results ??= new(); }
}

public enum VotingPhase { Draft, Open, Closed, Soon, Ended }
public static class Logic
{
    internal static string UnnamedRoundType(Guid electionId) => $"Unnamed round {electionId:D}";

    private static readonly string[] OfficerOrder =
    {
        "President", "Vice President", "Internal Vice President", "External Vice President", "Secretary",
        "Assistant Secretary", "Treasurer", "Auditor", "Business Manager", "Grade 7 Representative",
        "Grade 8 Representative", "Grade 9 Representative", "Grade 10 Representative", "Grade 11 Representative",
        "Grade 12 Representative", "P.O.", "Muse", "Escort", "Information Officer", "Creative Director",
        "Creative Team Member", "Peace Officer",
        "Bachelor of Science in Accounting Information System Representative",
        "Bachelor of Science in Business Administration Representative",
        "Bachelor of Science in Computer Engineering Representative",
        "Bachelor of Science in Information Technology Representative",
        "Bachelor of Science in Hospitality Management Representative",
        "Bachelor of Science in Tourism Management Representative", "Junior Councilor", "Senior Councilor"
    };

    public static List<Position> OrderPositions(IEnumerable<Position> positions) => positions.OrderBy(position =>
    {
        var index = Array.FindIndex(OfficerOrder, title => title.Equals(position.Title.Trim(),StringComparison.OrdinalIgnoreCase));
        return index < 0 ? int.MaxValue : index;
    }).ThenBy(position => position.Title).ToList();

    public static List<Position> ElectionPositionDefaults(string track,string audience) =>
        track is "school" or "primary" ? ClubPositions(audience) :
            DefaultPositions().Where(position=>position.Program is not ("SHS" or "JHS") &&
                AudienceAllowsPositionScope(audience,position.Program)).ToList();

    internal static bool AudienceAllowsPositionScope(string audience,string scope)
    {
        if (scope=="ALL") return audience=="ALL";
        if (scope is "" or "COLLEGE" || scope.StartsWith("BS",StringComparison.Ordinal))
            return audience switch
            {
                "ALL" or "COLLEGE" or "SHS_COLLEGE" => true,
                "BSBA_BSAIS" => scope is "" or "COLLEGE" or "BSBA" or "BSBAOM" or "BSAIS",
                "BSIT" or "BSHM" => scope is "" or "COLLEGE" || scope==audience,
                _ => false
            };
        if (IsShsStrandAudience(audience))
        {
            var separator=audience.IndexOf(':');
            var strand=audience[(separator+1)..];
            return scope is "SCHOOL" or "SHS" || scope==strand ||
                ((scope=="GRADE 11" || scope=="GRADE 12") &&
                    (separator==3 || audience.AsSpan(3,2).SequenceEqual(scope.AsSpan(6))));
        }
        if (audience.StartsWith("GRADE ",StringComparison.Ordinal))
        {
            var junior=audience is "GRADE 7" or "GRADE 8" or "GRADE 9" or "GRADE 10";
            return scope=="SCHOOL" || scope==audience || scope==(junior?"JHS":"SHS") ||
                (!junior && IsShsStrandAudience($"SHS:{scope}"));
        }
        var juniorScope=scope is "JHS" or "GRADE 7" or "GRADE 8" or "GRADE 9" or "GRADE 10";
        return audience switch
        {
            "ALL" or "SCHOOL" => true,
            "JHS" => scope=="SCHOOL" || juniorScope,
            "SHS" or "SHS_COLLEGE" => !juniorScope,
            _ => false
        };
    }

    public static List<Position> ClubPositions(string audience)
    {
        var generalScope = audience switch { "ALL" => "ALL", "COLLEGE" => "COLLEGE", _ => "SCHOOL" };
        var positions = new[] { "President", "Vice President", "Secretary", "Assistant Secretary", "Treasurer",
            "Auditor", "Business Manager", "P.O.", "Muse", "Escort" }
            .Select(title => ClubPosition(title,generalScope,title=="Business Manager"?3:1)).ToList();
        var grades = audience switch
        {
            "COLLEGE" => Enumerable.Empty<int>(),
            "JHS" => Enumerable.Range(7,4),
            _ when audience=="SHS" || audience.StartsWith("SHS:",StringComparison.Ordinal) => Enumerable.Range(11,2),
            _ when IsShsStrandAudience(audience) => new[] { audience.StartsWith("SHS11:",StringComparison.Ordinal) ? 11 : 12 },
            _ when audience.StartsWith("GRADE ",StringComparison.Ordinal) => new[] { int.Parse(audience[6..],System.Globalization.CultureInfo.InvariantCulture) },
            _ => Enumerable.Range(7,6)
        };
        positions.AddRange(grades.Select(grade => ClubPosition($"Grade {grade} Representative",$"GRADE {grade}",1)));
        if (IsShsStrandAudience(audience))
        {
            var strand=audience[(audience.IndexOf(':')+1)..];
            positions.Add(ClubPosition($"{(strand=="MAWD"?"ITMAWD":strand)} Representative",strand,1));
        }
        return OrderPositions(positions);
    }

    private static Position ClubPosition(string title, string scope, int limit) =>
        new() { Id="POS-"+Guid.NewGuid().ToString("N")[..10], Title=title, Program=scope, MaxSelections=limit };
    public static IReadOnlyDictionary<string,string> ShsStrandAudiences { get; } =
        (from grade in new[] { "","11","12" }
         from strand in new[] { "ABM","ASSH","BE","HUMSS","ICT","MAWD","STEM","GAS","TVL" }
         let label = strand=="MAWD" ? "ITMAWD (MAWD)" : strand
         select (Key:$"SHS{grade}:{strand}",Label:grade.Length==0 ? label : $"Grade {grade} · {label}"))
        .ToDictionary(item=>item.Key,item=>item.Label,StringComparer.Ordinal);

    public static bool IsShsStrandAudience(string audience) => ShsStrandAudiences.ContainsKey(audience);

    public static IReadOnlyDictionary<string,string> CollegeProgramAudiences { get; } = new Dictionary<string,string>
    {
        ["BSBA_BSAIS"] = "Business Administration (BSBA) and Accounting Information System (BSAIS)",
        ["BSHM"] = "Hospitality Management (BSHM)",
        ["BSIT"] = "Information Technology (BSIT)"
    };

    public static IReadOnlyDictionary<string,(string Label,string Audience)> ElectionClubs { get; } =
        new Dictionary<string,(string Label,string Audience)>(StringComparer.OrdinalIgnoreCase)
    {
        ["College Student Council"] = ("Tertiary","COLLEGE"),
        ["Young Manager’s Society"] = (CollegeProgramAudiences["BSBA_BSAIS"],"BSBA_BSAIS"),
        ["Hotelier & Restaurateur Society"] = (CollegeProgramAudiences["BSHM"],"BSHM"),
        ["Society of Information Technology Students"] = (CollegeProgramAudiences["BSIT"],"BSIT"),
        ["Beyond Words"] = ("High School & Tertiary","ALL"),
        ["Arts Club"] = ("High School","SCHOOL"),
        ["Performer’s Club"] = ("High School","SCHOOL"),
        ["Performing Arts’ Club"] = ("Tertiary","COLLEGE"),
        ["Music Club"] = ("Tertiary","COLLEGE"),
        ["Techno-Club"] = ("ITMAWD","SHS:MAWD"),
        ["Allights Club"] = ("HUMSS","SHS:HUMSS"),
        ["The Scientific League Club"] = ("STEM","SHS:STEM"),
        ["Business Club"] = ("ABM","SHS:ABM")
    };

    public static IReadOnlyDictionary<string, string> ElectionAudiences { get; } = new Dictionary<string, string>
    {
        ["ALL"] = "High School and Tertiary",
        ["SCHOOL"] = "High School (Junior and Senior High School)",
        ["SHS_COLLEGE"] = "SHS and College only",
        ["JHS"] = "Junior High School only (Grades 7–10)",
        ["SHS"] = "Senior High School only (Grades 11–12)",
        ["COLLEGE"] = "Tertiary"
    }.Concat(CollegeProgramAudiences).Concat(ShsStrandAudiences).ToDictionary(pair=>pair.Key,pair=>pair.Value,StringComparer.Ordinal);
    public static string LastVoterImportSummary { get; internal set; } = "";
    public static VotingPhase Phase(Db db)
    {
        if (!db.Open) return db.HasOpened ? VotingPhase.Closed : VotingPhase.Draft;
        var now=PhilippineNow();
        var today=now.ToString("yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture);
        var time=now.ToString("HH:mm",System.Globalization.CultureInfo.InvariantCulture);
        var start=string.CompareOrdinal(today,db.Election.Start);
        var end=string.CompareOrdinal(today,db.Election.End);
        if (db.Election.Start.Length>0 &&
            (start<0 || (start==0 && db.Election.StartTime.Length>0 && string.CompareOrdinal(time,db.Election.StartTime)<0)))
            return VotingPhase.Soon;
        if (db.Election.End.Length>0 &&
            (end>0 || (end==0 && db.Election.EndTime.Length>0 && string.CompareOrdinal(time,db.Election.EndTime)>=0)))
            return VotingPhase.Ended;
        return VotingPhase.Open;
    }

    public static DateTime PhilippineNow() => DateTime.UtcNow.AddHours(8);
    public static string OriginalName(Voter v) => string.IsNullOrWhiteSpace(v.First) ? v.Last : v.Last + "," + v.First + (string.IsNullOrWhiteSpace(v.Middle) ? "" : " " + v.Middle) + (string.IsNullOrWhiteSpace(v.Suffix) ? "" : " " + v.Suffix);
    public static List<Position> DefaultPositions()
    {
        var definitions = new[]
        {
            ("President", "Leads the student council and represents the entire student body.", ""),
            ("Internal Vice President", "Oversees internal affairs and the council committees.", ""),
            ("External Vice President", "Builds ties with other schools and organizations.", ""),
            ("Secretary", "Keeps the records and minutes of every council meeting.", ""),
            ("Treasurer", "Manages council funds and presents financial reports.", ""),
            ("Auditor", "Reviews finances and ensures accountability.", ""),
            ("Business Manager", "Handles fundraising and business partnerships.", ""),
            ("Information Officer", "Shares announcements and keeps students informed.", ""),
            ("Creative Director", "Leads the council's visual and creative projects.", ""),
            ("Creative Team Member", "Supports designs, content and creative campaigns.", ""),
            ("Peace Officer", "Promotes order, safety and student discipline.", ""),
            ("Bachelor of Science in Accounting Information System Representative", "Represents BSAIS students in the student council.", "BSAIS"),
            ("Bachelor of Science in Business Administration Representative", "Represents BSBA students in the student council.", "BSBA"),
            ("Bachelor of Science in Computer Engineering Representative", "Represents BSCPE students in the student council.", "BSCPE"),
            ("Bachelor of Science in Information Technology Representative", "Represents BSIT students in the student council.", "BSIT"),
            ("Bachelor of Science in Hospitality Management Representative", "Represents BSHM students in the student council.", "BSHM"),
            ("Bachelor of Science in Tourism Management Representative", "Represents BSTM students in the student council.", "BSTM"),
            ("Junior Councilor", "Represents junior students in council decisions.", ""),
            ("Senior Councilor", "Represents senior students in council decisions.", ""),
            ("SHS Representative", "Represents senior high school students.", "SHS"),
            ("JHS Representative", "Represents junior high school students.", "JHS")
        };
        return definitions.Select(x => new Position { Id = "POS-" + Guid.NewGuid().ToString("N")[..10], Title = x.Item1, Description = x.Item2, Program = x.Item3 }).ToList();
    }
    public static int ImportVoters(Db db)
    {
        LastVoterImportSummary = "";
        var path = new[] { Path.Combine(AppContext.BaseDirectory, "voters.tsv"), Path.Combine(Environment.CurrentDirectory, "voters.tsv") }.FirstOrDefault(File.Exists);
        if (path == null) return 0;
        var ids = new HashSet<string>(db.Voters.Select(v => v.Id), StringComparer.OrdinalIgnoreCase); var added = 0;
        foreach (var line in File.ReadLines(path, Encoding.UTF8)) { var p = line.Trim('\uFEFF').Split('\t'); if (p.Length < 4 || p[0].Length == 0 || !Regex.IsMatch(p[3], "^[0-9]{6}$") || !ids.Add(p[0])) continue; var name = p[1].Split(',', 2); var v = new Voter { Id=p[0], Last=name[0].Trim(), First=name.Length>1?name[1].Trim():"", Section=p[2], Pin=p[3], Status="Active" }; v.Name=OriginalName(v); db.Voters.Add(v); added++; }
        LastVoterImportSummary = $"Imported {added} voter records."; return added;
    }
}
