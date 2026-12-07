using Microsoft.Data.SqlClient;
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Text.Json;

namespace StiElection;

public sealed record ElectionResultRecord(string PositionId, string Position, string Program,
    string? CandidateId, string? CandidateName, int Votes);
public sealed record ElectionTurnout(int Eligible, int Participated);
public sealed record VotingCodeRecord(string StudentId, string Section, string Group, string Code);
public sealed record VoterCodeSession(string StudentId, Guid CodeId, string Division);
public sealed record PublishedElection(string Type, string Term, int Eligible, int Participated, List<ArchivedResult> Results);
public sealed record SchoolTurnout(string Group, int? GradeLevel, int Eligible, int Participated)
{
    public decimal TurnoutPercent => Eligible == 0 ? 0 : Math.Round(Participated * 100m / Eligible, 1);
}

/// <summary>SQL Server persistence and voting operations for the existing WinForms model.</summary>
public sealed class SqlElectionRepository
{
    private static readonly int HashIterations = 310_000;

    public static void CreatePasswordHash(string secret, out byte[] salt, out byte[] hash)
    {
        salt = RandomNumberGenerator.GetBytes(32);
        hash = Rfc2898DeriveBytes.Pbkdf2(secret, salt, HashIterations, HashAlgorithmName.SHA256, 32);
    }

    public static bool VerifyPassword(string secret, byte[]? salt, byte[]? expected)
    {
        if (salt == null || expected == null || salt.Length == 0 || expected.Length == 0) return false;
        var actual = Rfc2898DeriveBytes.Pbkdf2(secret, salt, HashIterations, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    public Db LoadOrSeed()
    {
        Logic.LastVoterImportSummary = "";
        using var connection = DatabaseConnection.CreateConnection();
        connection.Open();
        var electionId = FindCurrentElection(connection);
        if (electionId == null)
        {
            var db = LoadLegacyOrNew();
            db.ElectionId = Guid.NewGuid();
            db.ElectionSeriesId = db.ElectionId;
            db.SeriesCreatedAt = DateTime.UtcNow;
            db.HasOpened = db.Open;
            if (db.Positions.Count == 0) db.Positions = Logic.DefaultPositions();
            // Candidate seed data is deliberately not installed in a real election database.
            if (db.Voters.Count == 0) Logic.ImportVoters(db);
            SanitizeArchivedSnapshots(db);
            PersistInitial(connection, db);
            RemoveLegacyJson();
            return db;
        }
        RemoveLegacyJson();
        return ReadElection(connection, electionId.Value);
    }

    public Dictionary<Guid,Db> LoadCurrentElections()
    {
        using var connection = DatabaseConnection.CreateConnection();
        connection.Open();
        var ids = new List<Guid>();
        using (var command = new SqlCommand("SELECT ElectionId FROM dbo.Elections WHERE IsCurrent=1", connection))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) ids.Add(reader.GetGuid(0));
        return ids.Select(id => ReadElection(connection,id))
            .ToDictionary(election => election.ElectionSeriesId);
    }

    public Db CreateElectionTrack(string track, ElectionInfo settings)
    {
        using var connection = DatabaseConnection.CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction(IsolationLevel.Serializable);
        var election = new Db
        {
            ElectionId = Guid.NewGuid(), ElectionSeriesId = Guid.NewGuid(), SeriesCreatedAt = DateTime.UtcNow,
            ElectionTrack = track, Election = settings,
            Positions = Logic.ElectionPositionDefaults(track,settings.VoterAudience)
        };
        Execute(connection,transaction,@"

            INSERT dbo.Elections(ElectionId,ElectionType,Term,StartDate,EndDate,StartTime,EndTime,IsCurrent,VoterAudience,ElectionTrack,ElectionSeriesId)
                VALUES(@id,@type,@term,@start,@end,@startTime,@endTime,1,@audience,@track,@series);",
            ("@id",SqlDbType.UniqueIdentifier,election.ElectionId), ("@type",SqlDbType.NVarChar,settings.Type),
            ("@term",SqlDbType.NVarChar,settings.Term), ("@audience",SqlDbType.NVarChar,settings.VoterAudience),
            ("@start",SqlDbType.Date,DateOrNull(settings.Start)), ("@end",SqlDbType.Date,DateOrNull(settings.End)),
            ("@startTime",SqlDbType.Time,TimeOrNull(settings.StartTime)), ("@endTime",SqlDbType.Time,TimeOrNull(settings.EndTime)),
            ("@track",SqlDbType.NVarChar,track), ("@series",SqlDbType.UniqueIdentifier,election.ElectionSeriesId));
        SyncPositions(connection,transaction,election);
        election.Voters=ReadVoters(connection,election.ElectionId,transaction);
        transaction.Commit();
        return election;
    }

    public void Save(Db db, bool requireEditableBallot = false, bool updateRoster = false)
    {
        using var connection = DatabaseConnection.CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction(IsolationLevel.Serializable);
        if (requireEditableBallot) RequireEditableBallot(connection, transaction, db.ElectionId);
        SaveElection(connection, transaction, db, updateRoster);
        transaction.Commit();
    }

    internal int ImportSchoolRoster(IReadOnlyCollection<RosterStudent> students, Guid? expectedElectionId = null)
    {
        using var connection = DatabaseConnection.CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction(IsolationLevel.Serializable);
        RequireRosterClosed(connection,transaction);
        if (expectedElectionId==Guid.Empty)
            RequireNoCurrentElection(connection,transaction);
        else
        {
            using var current = new SqlCommand("SELECT ElectionId FROM dbo.Elections WHERE IsCurrent=1 AND (@expected IS NULL OR ElectionId=@expected) ORDER BY CreatedAt, ElectionId", connection, transaction);
            current.Parameters.Add("@expected",SqlDbType.UniqueIdentifier).Value=(object?)expectedElectionId ?? DBNull.Value;
            using (var reader=current.ExecuteReader())
            {
                if (!reader.Read()) throw new InvalidOperationException("The election changed or no current election is available.");
                if (reader.Read()) throw new InvalidOperationException("Import the shared roster from the Voters page of the election you are managing.");
            }
        }

        using (var create = new SqlCommand(@"
            CREATE TABLE #ImportRoster (StudentId nvarchar(50) COLLATE DATABASE_DEFAULT NOT NULL PRIMARY KEY,
                FullName nvarchar(100) COLLATE DATABASE_DEFAULT NOT NULL,
                VotingSection nvarchar(80) COLLATE DATABASE_DEFAULT NOT NULL, GradeLevel tinyint NULL,
                ClassSection nvarchar(80) COLLATE DATABASE_DEFAULT NULL, ShsStrand nvarchar(30) COLLATE DATABASE_DEFAULT NULL,
                ExpectedDivision nvarchar(8) COLLATE DATABASE_DEFAULT NULL);",
            connection, transaction))
            create.ExecuteNonQuery();

        var rows = new DataTable();
        rows.Columns.Add("StudentId", typeof(string));
        rows.Columns.Add("FullName", typeof(string));
        rows.Columns.Add("VotingSection", typeof(string));
        rows.Columns.Add("GradeLevel", typeof(byte));
        rows.Columns.Add("ClassSection", typeof(string));
        rows.Columns.Add("ShsStrand", typeof(string));
        rows.Columns.Add("ExpectedDivision", typeof(string));
        foreach (var student in students)
            rows.Rows.Add(student.Id,student.Name,student.VotingSection,
                student.GradeLevel.HasValue ? (byte)student.GradeLevel.Value : DBNull.Value,
                student.ClassSection.Length == 0 ? DBNull.Value : student.ClassSection,
                student.ShsStrand.Length == 0 ? DBNull.Value : student.ShsStrand,
                (object?)student.Division ?? DBNull.Value);
        using (var copy = new SqlBulkCopy(connection, SqlBulkCopyOptions.CheckConstraints, transaction) { DestinationTableName="#ImportRoster" })
        {
            foreach (DataColumn column in rows.Columns) copy.ColumnMappings.Add(column.ColumnName,column.ColumnName);
            copy.WriteToServer(rows);
        }
        var missingDivisions=new List<string>();
        using (var check=new SqlCommand(@"SELECT i.StudentId FROM #ImportRoster i
            CROSS APPLY dbo.StudentVotingGroup(i.VotingSection) g
            WHERE g.Cohort IS NULL OR (i.ExpectedDivision IS NOT NULL AND i.ExpectedDivision<>g.Cohort);",connection,transaction))
        using (var reader=check.ExecuteReader())
            while(reader.Read()) missingDivisions.Add(reader.GetString(0));
        if (missingDivisions.Count>0)
            throw new InvalidOperationException($"Missing or conflicting divisions for {missingDivisions.Count} student IDs: {string.Join(", ",missingDivisions.Take(20))}. No students were imported.");
        var conflicts = new List<string>();
        using (var check = new SqlCommand(@"
            SELECT i.StudentId FROM #ImportRoster i JOIN dbo.Students s ON s.StudentId=i.StudentId
            WHERE REPLACE(UPPER(i.FullName),N' ',N'') <>
                  REPLACE(UPPER(CASE WHEN s.FirstName=N'' THEN s.LastName ELSE
                      CONCAT(s.LastName,N',',s.FirstName,s.MiddleName,s.Suffix) END),N' ',N'')
              OR UPPER(i.VotingSection)<>UPPER(s.Section)
              OR (i.GradeLevel<>s.GradeLevel) OR (UPPER(i.ClassSection)<>UPPER(s.ClassSection))
              OR (UPPER(i.ShsStrand)<>UPPER(s.ShsStrand));", connection, transaction))
        using (var reader = check.ExecuteReader())
            while (reader.Read()) conflicts.Add(reader.GetString(0));
        if (conflicts.Count > 0)
            throw new InvalidOperationException($"The roster conflicts with {conflicts.Count} existing student IDs: {string.Join(", ", conflicts.Take(20))}. No students were imported.");

        using var save = new SqlCommand(@"
            UPDATE s SET GradeLevel=COALESCE(s.GradeLevel,i.GradeLevel),
                ClassSection=COALESCE(s.ClassSection,i.ClassSection),ShsStrand=COALESCE(s.ShsStrand,i.ShsStrand)
            FROM dbo.Students s JOIN #ImportRoster i ON i.StudentId=s.StudentId
            WHERE (s.GradeLevel IS NULL AND i.GradeLevel IS NOT NULL)
                OR (s.ClassSection IS NULL AND i.ClassSection IS NOT NULL)
                OR (s.ShsStrand IS NULL AND i.ShsStrand IS NOT NULL);
            INSERT dbo.Students(StudentId,LastName,FirstName,Section,GradeLevel,ClassSection,ShsStrand,PinSalt,PinHash)
            SELECT i.StudentId,i.FullName,N'',i.VotingSection,i.GradeLevel,i.ClassSection,i.ShsStrand,CRYPT_GEN_RANDOM(32),CRYPT_GEN_RANDOM(32)
            FROM #ImportRoster i WHERE NOT EXISTS (SELECT 1 FROM dbo.Students s WHERE s.StudentId=i.StudentId);
            SELECT @@ROWCOUNT;", connection, transaction);
        var inserted = Convert.ToInt32(save.ExecuteScalar(), CultureInfo.InvariantCulture);
        transaction.Commit();
        return inserted;
    }

    public void RestoreArchive(Guid currentElectionId, Db restored, string archiveId)
    {
        using var connection = DatabaseConnection.CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction(IsolationLevel.Serializable);
        RequireDraft(connection, transaction, currentElectionId);
        using (var check = new SqlCommand(@"SELECT 1 FROM dbo.ElectionArchives a WITH (UPDLOCK,HOLDLOCK)
            JOIN dbo.Elections archived ON archived.ElectionId=a.ElectionId
            JOIN dbo.Elections currentElection ON currentElection.ElectionId=@current AND currentElection.ElectionSeriesId=archived.ElectionSeriesId AND currentElection.IsCurrent=1
            WHERE a.ArchiveId=@id AND a.ElectionId=@restored AND a.PublishedAt IS NULL", connection, transaction))
        {
            check.Parameters.Add("@id", SqlDbType.NVarChar, 50).Value = archiveId;
            check.Parameters.Add("@current",SqlDbType.UniqueIdentifier).Value=currentElectionId;
            check.Parameters.Add("@restored",SqlDbType.UniqueIdentifier).Value=restored.ElectionId;
            if (check.ExecuteScalar() is null)
                throw new InvalidOperationException("A published archive cannot be undone.");
        }
        SaveElection(connection, transaction, restored, updateRoster: false);
        Execute(connection, transaction, "DELETE FROM dbo.ElectionArchives WHERE ArchiveId=@id",
            ("@id", SqlDbType.NVarChar, archiveId));
        transaction.Commit();
    }

    public void PublishArchive(string archiveId, string administratorId)
    {
        using var connection = DatabaseConnection.CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction();
        using var command = new SqlCommand(@"
            UPDATE a SET PublishedAt=SYSUTCDATETIME()
            FROM dbo.ElectionArchives a
            JOIN dbo.Elections e ON e.ElectionId=a.ElectionId
            WHERE a.ArchiveId=@id AND a.PublishedAt IS NULL AND a.SnapshotJson IS NOT NULL
              AND e.IsCurrent=0 AND e.IsOpen=0
              AND EXISTS (SELECT 1 FROM dbo.Administrators WHERE AdministratorId=@admin AND IsActive=1);
            IF @@ROWCOUNT=1
                INSERT dbo.AdminActivityLogs(AdministratorId,Action,Details) VALUES(@admin,N'Publish election results',@id);
            ELSE IF NOT EXISTS (SELECT 1 FROM dbo.ElectionArchives WHERE ArchiveId=@id AND PublishedAt IS NOT NULL)
                THROW 51025, 'Only closed, archived elections can be published by an active administrator.', 1;",
            connection, transaction);
        command.Parameters.Add("@id", SqlDbType.NVarChar, 50).Value = archiveId;
        command.Parameters.Add("@admin", SqlDbType.NVarChar, 50).Value = administratorId;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public PublishedElection? GetPublishedElection(string archiveId)
    {
        using var connection = DatabaseConnection.CreateConnection();
        connection.Open();
        using var command = new SqlCommand(@"
            SELECT e.ElectionType,e.Term,a.EligibleVoters,a.ParticipatingVoters,
                   COALESCE(JSON_QUERY(a.SnapshotJson,N'$.Results'),JSON_QUERY(a.SnapshotJson,N'$.results'))
            FROM dbo.ElectionArchives a JOIN dbo.Elections e ON e.ElectionId=a.ElectionId
            WHERE a.ArchiveId=@id AND a.PublishedAt IS NOT NULL AND e.IsCurrent=0 AND e.IsOpen=0;", connection);
        command.Parameters.Add("@id", SqlDbType.NVarChar, 50).Value = archiveId;
        using var reader = command.ExecuteReader(CommandBehavior.SingleRow);
        if (!reader.Read()) return null;
        return new PublishedElection(reader.GetString(0),reader.GetString(1),reader.GetInt32(2),reader.GetInt32(3),
            ReadArchiveResults(reader,4));
    }

    private static void SaveElection(SqlConnection connection, SqlTransaction transaction, Db db, bool updateRoster)
    {
        PrepareCurrentElection(connection, transaction, db);
        SyncPositions(connection, transaction, db);
        SyncCandidates(connection, transaction, db);
        if (updateRoster) SyncStudents(connection, transaction, db);
    }

    public void UpdateSettings(Db db, ElectionInfo settings, bool open)
    {
        using var connection = DatabaseConnection.CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction(IsolationLevel.Serializable);
        using var command = new SqlCommand(@"
            DECLARE @wasOpen bit, @hasVotes bit=0, @divisionSettingsLocked bit, @track nvarchar(8);
            SELECT @wasOpen=IsOpen,@divisionSettingsLocked=DivisionBallotLocked,@track=ElectionTrack
                FROM dbo.Elections WITH (UPDLOCK,HOLDLOCK)
                WHERE ElectionId=@id AND IsCurrent=1;
            IF @wasOpen IS NULL
                THROW 51020, 'The current election changed. Reload the page and try again.', 1;
            IF (@track=N'school' AND @audience NOT IN (N'SCHOOL',N'JHS',N'SHS')
                AND LEFT(@audience,4)<>N'SHS:' AND LEFT(@audience,6) NOT IN (N'SHS11:',N'SHS12:'))
                OR (@track=N'college' AND @audience NOT IN (N'COLLEGE',N'BSBA_BSAIS',N'BSHM',N'BSIT'))
                THROW 51021, 'The voting audience must match the election group.', 1;

            IF EXISTS (SELECT 1 FROM dbo.Ballots WHERE ElectionId=@id)
                OR EXISTS (SELECT 1 FROM dbo.VoterParticipation WHERE ElectionId=@id)
                SET @hasVotes=1;
            IF @open=1 AND @wasOpen=0 AND @hasVotes=1
                THROW 51023, 'This closed election has recorded votes. Archive it to start a new election.', 1;
            IF (@wasOpen=1 OR @hasVotes=1 OR @divisionSettingsLocked=1) AND EXISTS
            (
                SELECT @type,@term,@start,@end,@startTime,@endTime,@audience
                EXCEPT
                SELECT ElectionType,Term,StartDate,EndDate,StartTime,EndTime,VoterAudience FROM dbo.Elections WHERE ElectionId=@id
            )
                THROW 51024, 'Election details can only be changed while voting is closed and no votes are recorded.', 1;
            UPDATE dbo.Elections SET ElectionType=@type,Term=@term,StartDate=@start,EndDate=@end,StartTime=@startTime,EndTime=@endTime,IsOpen=@open,
                VoterAudience=@audience, HasOpened=CASE WHEN @open=1 THEN 1 ELSE HasOpened END,
                DivisionBallotLocked=CASE WHEN @open=1 AND @audience=N'SHS_COLLEGE' THEN 1 ELSE DivisionBallotLocked END
                WHERE ElectionId=@id;
            IF @open=1 AND @wasOpen=0 AND @audience=N'SHS_COLLEGE'
                AND (SELECT COUNT(DISTINCT s.VotingDivision) FROM dbo.Students s WHERE s.IsActive=1
                    AND s.VotingDivision IN (N'SHS',N'COLLEGE')
                    AND EXISTS (SELECT 1 FROM dbo.EligibleBallotPositions(@id,s.Section)))<>2
                THROW 51021, 'Configure an eligible roster and ballot positions for both SHS and College before opening voting.', 1;
            IF @open=1 AND @wasOpen=0 AND NOT EXISTS
            (
                SELECT 1 FROM dbo.Students s WHERE s.IsActive=1
                AND EXISTS (SELECT 1 FROM dbo.EligibleBallotPositions(@id,s.Section))
            )
                THROW 51021, 'Add eligible students before opening voting.', 1;
            IF @open=1 AND @wasOpen=0 AND EXISTS
            (
                SELECT 1 FROM dbo.Students s WHERE s.IsActive=1
                AND EXISTS (SELECT 1 FROM dbo.EligibleBallotPositions(@id,s.Section))
                AND NOT EXISTS
                (
                    SELECT 1 FROM dbo.EligibleBallotPositions(@id,s.Section) p
                    JOIN dbo.Candidates c ON c.ElectionId=@id AND c.PositionId=p.PositionId
                )
            )
                THROW 51022, 'Every eligible student needs at least one candidate in their voting group or program.', 1;", connection, transaction);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = db.ElectionId;
        command.Parameters.Add("@type", SqlDbType.NVarChar, 100).Value = settings.Type;
        command.Parameters.Add("@term", SqlDbType.NVarChar, 30).Value = settings.Term;
        AddElectionSchedule(command,settings);
        command.Parameters.Add("@open", SqlDbType.Bit).Value = open;
        command.Parameters.Add("@audience", SqlDbType.NVarChar, 12).Value = settings.VoterAudience;
        command.ExecuteNonQuery();
        if (open)
        {
            using var readiness = new SqlCommand(@"
                IF EXISTS (
                    SELECT 1 FROM dbo.Students s
                    WHERE s.IsActive=1 AND s.VotingDivision IS NOT NULL
                      AND EXISTS (SELECT 1 FROM dbo.EligibleBallotPositions(@id,s.Section))
                      AND NOT EXISTS (SELECT 1 FROM dbo.VoterParticipation p WHERE p.ElectionId=@id AND p.StudentId=s.StudentId)
                      AND NOT EXISTS (SELECT 1 FROM dbo.ElectionAccessCodes vc
                          WHERE vc.ElectionId=@id AND vc.StudentId=s.StudentId AND vc.Division=s.VotingDivision
                            AND vc.UsedAt IS NULL AND vc.RevokedAt IS NULL))
                    THROW 51025, 'Generate voting codes on the Voters page before opening. If codes were already generated, reissue codes for eligible students who need one.', 1;",
                connection, transaction);
            readiness.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = db.ElectionId;
            readiness.ExecuteNonQuery();
        }
        transaction.Commit();
        db.Election = settings;
        db.Open = open;
        db.HasOpened |= open;
    }

    private const int VotingCodeCapacity = 1_000_000;

    public int GenerateVotingCodes(Guid electionId)
    {
        using var connection = DatabaseConnection.CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction(IsolationLevel.Serializable);
        LockCurrentElectionForCodes(connection,transaction,electionId);
        if (HasGeneratedVotingCodes(connection, transaction, electionId))
            throw new InvalidOperationException("Voting codes have already been generated for this election.");
        var count = IssueVotingCodes(connection,transaction,electionId);
        if (count == 0)
            throw new InvalidOperationException("Add eligible voters and configure their ballot positions before generating codes.");
        Execute(connection, transaction,
            "UPDATE dbo.Elections SET VotingCodesGeneratedAt=SYSUTCDATETIME() WHERE ElectionId=@id;",
            ("@id", SqlDbType.UniqueIdentifier, electionId));
        transaction.Commit();
        return count;
    }

    public bool HasGeneratedVotingCodes(Guid electionId)
    {
        using var connection = DatabaseConnection.CreateConnection();
        connection.Open();
        return HasGeneratedVotingCodes(connection, null, electionId);
    }

    private static bool HasGeneratedVotingCodes(SqlConnection connection, SqlTransaction? transaction, Guid electionId)
    {
        using var command = new SqlCommand(
            "SELECT 1 FROM dbo.Elections WHERE ElectionId=@id AND VotingCodesGeneratedAt IS NOT NULL", connection, transaction);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = electionId;
        return command.ExecuteScalar() is not null;
    }

    private static int IssueVotingCodes(SqlConnection connection, SqlTransaction transaction, Guid electionId)
    {
        var students = new List<(string Id,string Division)>();
        using (var read = new SqlCommand(@"
            SELECT s.StudentId,s.VotingDivision,vc.CodeId,vc.Division,p.StudentId
            FROM dbo.Students s
            LEFT JOIN dbo.ElectionAccessCodes vc ON vc.StudentId=s.StudentId AND vc.ElectionId=@id AND vc.RevokedAt IS NULL
            LEFT JOIN dbo.VoterParticipation p ON p.StudentId=s.StudentId AND p.ElectionId=@id
            WHERE s.IsActive=1 AND s.VotingDivision IS NOT NULL
              AND EXISTS (SELECT 1 FROM dbo.EligibleBallotPositions(@id,s.Section));", connection,transaction))
        {
            read.Parameters.Add("@id",SqlDbType.UniqueIdentifier).Value=electionId;
            using var reader=read.ExecuteReader();
            var eligibleCount=0;
            while(reader.Read())
            {
                eligibleCount++;
                if (!reader.IsDBNull(4)) continue;
                if (reader.IsDBNull(2)) students.Add((reader.GetString(0),reader.GetString(1)));
                else if (reader.GetString(1)!=reader.GetString(3))
                    throw new InvalidOperationException("A student's division changed after receiving a code. Reissue their code before opening voting.");
            }
            if (eligibleCount>VotingCodeCapacity)
                throw new InvalidOperationException("Voting requires at most 1,000,000 eligible students per election.");
        }
        if (students.Count==0) return 0;
        var used=ReadIssuedVotingCodes(connection,transaction);
        if (students.Count>VotingCodeCapacity-used.Count)
            throw new InvalidOperationException("There are not enough unused six-digit codes across the current elections.");
        var rows=new List<object>(students.Count);
        foreach(var student in students)
        {
            var code=NextVotingCode(electionId,used);
            rows.Add(new { student.Id,student.Division,Lookup=Convert.ToHexString(code.Lookup),
                Protected=Convert.ToHexString(code.Protected) });
        }
        using var insert=new SqlCommand(@"
            INSERT dbo.ElectionAccessCodes(ElectionId,StudentId,Division,CodeLookup,ProtectedCode)
            SELECT @id,StudentId,Division,CONVERT(binary(32),Lookup,2),CONVERT(binary(34),Protected,2)
            FROM OPENJSON(@rows) WITH (StudentId nvarchar(50) '$.Id',Division nvarchar(8) '$.Division',
                Lookup varchar(64) '$.Lookup',Protected varchar(68) '$.Protected');",connection,transaction);
        insert.Parameters.Add("@id",SqlDbType.UniqueIdentifier).Value=electionId;
        insert.Parameters.Add("@rows",SqlDbType.NVarChar,-1).Value=JsonSerializer.Serialize(rows);
        return insert.ExecuteNonQuery();
    }

    public void ReissueVotingCode(Guid electionId, string studentId)
    {
        using var connection=DatabaseConnection.CreateConnection();
        connection.Open();
        using var transaction=connection.BeginTransaction(IsolationLevel.Serializable);
        LockCurrentElectionForCodes(connection,transaction,electionId);
        if (!HasGeneratedVotingCodes(connection, transaction, electionId))
            throw new InvalidOperationException("Generate voting codes before issuing a replacement code.");
        using var eligible = new SqlCommand(@"
            SELECT s.VotingDivision FROM dbo.Students s
            WHERE s.StudentId=@student AND s.IsActive=1 AND s.VotingDivision IS NOT NULL
            AND EXISTS (SELECT 1 FROM dbo.EligibleBallotPositions(@id,s.Section))
            AND NOT EXISTS (SELECT 1 FROM dbo.VoterParticipation p WHERE p.ElectionId=@id AND p.StudentId=s.StudentId);",connection,transaction);
        eligible.Parameters.Add("@id",SqlDbType.UniqueIdentifier).Value=electionId;
        eligible.Parameters.Add("@student",SqlDbType.NVarChar,50).Value=studentId;
        var division=eligible.ExecuteScalar() as string ??
            throw new InvalidOperationException("The student must be eligible and must not have voted to receive a replacement code.");
        var code=NextVotingCode(electionId,ReadIssuedVotingCodes(connection,transaction));
        using var replace = new SqlCommand(@"
            UPDATE dbo.ElectionAccessCodes SET RevokedAt=SYSUTCDATETIME()
                WHERE ElectionId=@id AND StudentId=@student AND RevokedAt IS NULL;
            INSERT dbo.ElectionAccessCodes(ElectionId,StudentId,Division,CodeLookup,ProtectedCode)
                VALUES(@id,@student,@division,@lookup,@protected);",connection,transaction);
        replace.Parameters.Add("@id",SqlDbType.UniqueIdentifier).Value=electionId;
        replace.Parameters.Add("@student",SqlDbType.NVarChar,50).Value=studentId;
        replace.Parameters.Add("@division",SqlDbType.NVarChar,8).Value=division;
        replace.Parameters.Add("@lookup",SqlDbType.Binary,32).Value=code.Lookup;
        replace.Parameters.Add("@protected",SqlDbType.Binary,34).Value=code.Protected;
        replace.ExecuteNonQuery();
        transaction.Commit();
    }

    private static void LockCurrentElectionForCodes(SqlConnection connection, SqlTransaction transaction, Guid electionId)
    {
        using var allocationLock=new SqlCommand(@"
            DECLARE @result int;
            EXEC @result=sys.sp_getapplock @Resource=N'StiElection.VotingCodeAllocation',
                @LockMode=N'Exclusive',@LockOwner=N'Transaction',@LockTimeout=10000;
            IF @result<0 THROW 51028,'Another code update is in progress. Try again shortly.',1;",connection,transaction);
        allocationLock.ExecuteNonQuery();
        using var command=new SqlCommand("SELECT 1 FROM dbo.Elections WITH (UPDLOCK,HOLDLOCK) WHERE ElectionId=@id AND IsCurrent=1",connection,transaction);
        command.Parameters.Add("@id",SqlDbType.UniqueIdentifier).Value=electionId;
        if (command.ExecuteScalar() is null) throw new InvalidOperationException("The current election changed. Reload the page and try again.");
    }

    private static HashSet<string> ReadIssuedVotingCodes(SqlConnection connection, SqlTransaction transaction)
    {
        using var command=new SqlCommand(@"
            SELECT c.ElectionId,c.ProtectedCode
            FROM dbo.ElectionAccessCodes c
            JOIN dbo.Elections e ON e.ElectionId=c.ElectionId
            WHERE e.IsCurrent=1;",connection,transaction);
        using var reader=command.ExecuteReader();
        var codes=new HashSet<string>(StringComparer.Ordinal);
        while(reader.Read()) codes.Add(VotingCodeProtection.Read(reader.GetGuid(0),(byte[])reader[1]));
        return codes;
    }

    private static (byte[] Lookup,byte[] Protected) NextVotingCode(Guid electionId, HashSet<string> issued)
    {
        if (issued.Count>=VotingCodeCapacity)
            throw new InvalidOperationException("There are no unused six-digit codes across the current elections.");
        var start=RandomNumberGenerator.GetInt32(VotingCodeCapacity);
        // After random collision retries, walk the whole space from a random start.
        for(var attempt=0;attempt<VotingCodeCapacity+32;attempt++)
        {
            var value=attempt<32 ? RandomNumberGenerator.GetInt32(VotingCodeCapacity) : (start+attempt-32)%VotingCodeCapacity;
            var code=value.ToString("D6",CultureInfo.InvariantCulture);
            if(issued.Add(code))
                return (VotingCodeProtection.Lookup(electionId,code),VotingCodeProtection.Protect(electionId,code));
        }
        throw new InvalidOperationException("There are no unused six-digit codes across the current elections.");
    }

    public List<Guid> FindElectionsForVotingCode(string code)
    {
        using var connection=DatabaseConnection.CreateConnection();
        connection.Open();
        var current=new List<Guid>();
        using (var command=new SqlCommand("SELECT ElectionId FROM dbo.Elections WHERE IsCurrent=1",connection))
        using (var reader=command.ExecuteReader())
            while(reader.Read()) current.Add(reader.GetGuid(0));

        if (current.Count==0) return [];
        var lookups=current.Select(id=>new { ElectionId=id, Lookup=Convert.ToHexString(VotingCodeProtection.Lookup(id,code)) });
        using var match=new SqlCommand(@"
            SELECT TOP (2) c.ElectionId
            FROM OPENJSON(@lookups) WITH (ElectionId uniqueidentifier,Lookup varchar(64)) keys
            JOIN dbo.ElectionAccessCodes c ON c.ElectionId=keys.ElectionId AND c.CodeLookup=CONVERT(binary(32),keys.Lookup,2)
            JOIN dbo.Elections e ON e.ElectionId=c.ElectionId AND e.IsCurrent=1;",connection);
        match.Parameters.Add("@lookups",SqlDbType.NVarChar,-1).Value=JsonSerializer.Serialize(lookups);
        using var matches=match.ExecuteReader();
        var elections=new List<Guid>();
        while(matches.Read()) elections.Add(matches.GetGuid(0));
        return elections;
    }

    public VoterCodeSession? FindVoterByCode(Guid electionId, string code, out bool alreadyUsed)
    {
        using var connection=DatabaseConnection.CreateConnection();
        connection.Open();
        using var command=new SqlCommand(@"
            SELECT vc.StudentId,vc.CodeId,vc.Division,vc.UsedAt FROM dbo.ElectionAccessCodes vc
            JOIN dbo.Students s ON s.StudentId=vc.StudentId AND s.IsActive=1 AND s.VotingDivision=vc.Division
            JOIN dbo.Elections e ON e.ElectionId=vc.ElectionId AND e.IsCurrent=1 AND e.IsOpen=1
            CROSS APPLY dbo.WithinVotingWindow(e.StartDate,e.StartTime,e.EndDate,e.EndTime,
                DATEADD(hour,8,SYSUTCDATETIME())) windowStatus
            WHERE vc.ElectionId=@id AND vc.CodeLookup=@lookup AND vc.RevokedAt IS NULL
              AND EXISTS (SELECT 1 FROM dbo.EligibleBallotPositions(e.ElectionId,s.Section))
              AND (vc.UsedAt IS NOT NULL OR NOT EXISTS (SELECT 1 FROM dbo.VoterParticipation p
                              WHERE p.ElectionId=vc.ElectionId AND p.StudentId=vc.StudentId));",connection);
        command.Parameters.Add("@id",SqlDbType.UniqueIdentifier).Value=electionId;
        command.Parameters.Add("@lookup",SqlDbType.Binary,32).Value=VotingCodeProtection.Lookup(electionId,code);
        using var reader=command.ExecuteReader(CommandBehavior.SingleRow);
        var found=reader.Read();
        alreadyUsed=found && !reader.IsDBNull(3);
        return found && !alreadyUsed ? new VoterCodeSession(reader.GetString(0),reader.GetGuid(1),reader.GetString(2)) : null;
    }

    public bool? GetVotingCodeUse(Guid electionId, VoterCodeSession access)
    {
        using var connection=DatabaseConnection.CreateConnection();
        connection.Open();
        using var command=new SqlCommand(@"
            SELECT CONVERT(bit,CASE WHEN vc.UsedAt IS NULL THEN 0 ELSE 1 END)
            FROM dbo.ElectionAccessCodes vc JOIN dbo.Students s ON s.StudentId=vc.StudentId
            WHERE vc.ElectionId=@id AND vc.StudentId=@student AND vc.CodeId=@code
              AND vc.Division=@division AND vc.Division=s.VotingDivision AND vc.RevokedAt IS NULL AND s.IsActive=1;",connection);
        command.Parameters.Add("@id",SqlDbType.UniqueIdentifier).Value=electionId;
        command.Parameters.Add("@student",SqlDbType.NVarChar,50).Value=access.StudentId;
        command.Parameters.Add("@code",SqlDbType.UniqueIdentifier).Value=access.CodeId;
        command.Parameters.Add("@division",SqlDbType.NVarChar,8).Value=access.Division;
        return command.ExecuteScalar() as bool?;
    }

    public List<VotingCodeRecord> GetVotingCodes(Guid electionId)
    {
        using var connection=DatabaseConnection.CreateConnection();
        connection.Open();
        using var command=new SqlCommand(@"
            SELECT vc.StudentId,s.Section,vc.ProtectedCode,
                CASE WHEN s.VotingDivision='COLLEGE' THEN info.ProgramCode
                     WHEN COALESCE(s.GradeLevel,info.GradeLevel) IS NOT NULL
                         THEN CONCAT('Grade ',COALESCE(s.GradeLevel,info.GradeLevel))
                     ELSE s.VotingDivision END AS CodeGroup
            FROM dbo.ElectionAccessCodes vc
            JOIN dbo.Students s ON s.StudentId=vc.StudentId AND s.IsActive=1 AND s.VotingDivision=vc.Division
            JOIN dbo.Elections e ON e.ElectionId=vc.ElectionId AND e.IsCurrent=1
            CROSS APPLY dbo.StudentVotingGroup(s.Section) info
            WHERE vc.ElectionId=@id AND vc.RevokedAt IS NULL AND vc.UsedAt IS NULL
              AND EXISTS (SELECT 1 FROM dbo.EligibleBallotPositions(@id,s.Section))
              AND NOT EXISTS (SELECT 1 FROM dbo.VoterParticipation p
                              WHERE p.ElectionId=vc.ElectionId AND p.StudentId=vc.StudentId)
            ORDER BY s.Section,vc.StudentId;",connection);
        command.Parameters.Add("@id",SqlDbType.UniqueIdentifier).Value=electionId;
        using var reader=command.ExecuteReader();
        var rows=new List<VotingCodeRecord>();
        while(reader.Read()) rows.Add(new VotingCodeRecord(reader.GetString(0),reader.GetString(1),reader.GetString(3),
            VotingCodeProtection.Read(electionId,(byte[])reader[2])));
        return rows;
    }

    public void ArchiveAndStartNext(Db db, ElectionInfo? nextElection, string candidateOption, bool automaticArchive)
    {
        var startingNewRound = nextElection is null;
        var club = candidateOption == "club";
        var advanceSchoolYear = !startingNewRound && !automaticArchive && !club && db.ElectionTrack=="primary";
        var oldElectionId = db.ElectionId;
        using var connection = DatabaseConnection.CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction(IsolationLevel.Serializable);
        using (var current = new SqlCommand(@"SELECT IsOpen FROM dbo.Elections WITH (UPDLOCK,HOLDLOCK)
            WHERE ElectionId=@id AND IsCurrent=1", connection, transaction))
        {
            current.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = oldElectionId;
            if (current.ExecuteScalar() is not bool isOpen)
                throw new InvalidOperationException("The current election changed. Reload the page and try again.");
            if (isOpen && (startingNewRound || !automaticArchive))
                throw new InvalidOperationException("Close voting in Settings before archiving this election.");
        }
        var source = ReadElection(connection, oldElectionId, transaction);
        var newElectionId = Guid.NewGuid();
        nextElection ??= new ElectionInfo
        {
            Type = Logic.UnnamedRoundType(newElectionId),
            Term = source.Election.Term,
            Start = source.Election.Start,
            End = source.Election.End,
            StartTime = source.Election.StartTime,
            EndTime = source.Election.EndTime,
            VoterAudience = source.Election.VoterAudience
        };
        source.Open = false;
        var turnout = GetTurnout(connection, oldElectionId, transaction);
        var archive = BuildArchive(source, turnout);
        var newPositions = club ? Logic.ClubPositions(nextElection.VoterAudience) : source.Positions.Select(p => new Position
        {
            Id = "POS-" + Guid.NewGuid().ToString("N")[..10],
            Title = p.Title,
            Description = p.Description,
            Program = p.Program,
            MaxSelections = p.MaxSelections, YearLevel = p.YearLevel, ShowInWorkspace = p.ShowInWorkspace
        }).ToList();
        var positionMap = source.Positions.Zip(newPositions).ToDictionary(x => x.First.Id, x => x.Second.Id);
        var newCandidates = candidateOption == "carry"
            ? source.Candidates.Select(c => new Candidate
            {
                Id = "CAND-" + Guid.NewGuid().ToString("N")[..10],
                Pos = positionMap[c.Pos],
                Name = c.Name,
                Av = c.Av,
                Photo = c.Photo,
                GroupDescription = c.GroupDescription
            }).ToList()
            : new List<Candidate>();

        var nextVoters = source.Voters.Select(v => new Voter
        {
            Id = v.Id, Name = v.Name, Last = v.Last, First = v.First, Middle = v.Middle, Suffix = v.Suffix,
            Pin = v.Pin, PinSalt = v.PinSalt?.ToArray(), PinHash = v.PinHash?.ToArray(),
            Section = v.Section, Status = v.Status, VotingDivision = v.VotingDivision, GradeLevel = v.GradeLevel, Voted = false
        }).ToList();
        foreach (var voter in advanceSchoolYear ? nextVoters : Enumerable.Empty<Voter>())
        {
            if (IsFourthYear(voter.Section)) voter.Status = "Graduated";
            else if (!string.Equals(voter.Status, "Graduated", StringComparison.OrdinalIgnoreCase)) voter.Section = PromoteSection(voter.Section);
        }

        Execute(connection, transaction, "UPDATE dbo.Elections SET IsCurrent=0, IsOpen=0 WHERE ElectionId=@id", ("@id", SqlDbType.UniqueIdentifier, oldElectionId));

        using (var insertElection = new SqlCommand(@"INSERT dbo.Elections(ElectionId,ElectionType,Term,StartDate,EndDate,StartTime,EndTime,IsOpen,IsCurrent,VoterAudience,ElectionTrack,ElectionSeriesId)
                VALUES(@id,@type,@term,@start,@end,@startTime,@endTime,0,1,@audience,@track,@series)", connection, transaction))
        {
                insertElection.Parameters.AddWithValue("@id", newElectionId);
                insertElection.Parameters.AddWithValue("@type", nextElection.Type);
                insertElection.Parameters.AddWithValue("@term", nextElection.Term);
                AddElectionSchedule(insertElection,nextElection);
                insertElection.Parameters.Add("@audience", SqlDbType.NVarChar, 12).Value = nextElection.VoterAudience;
            insertElection.Parameters.Add("@track", SqlDbType.NVarChar, 8).Value = source.ElectionTrack;
                insertElection.Parameters.Add("@series", SqlDbType.UniqueIdentifier).Value = source.ElectionSeriesId;
            insertElection.ExecuteNonQuery();
        }

        using (var insertArchive = new SqlCommand(@"INSERT dbo.ElectionArchives(ArchiveId,ElectionId,EligibleVoters,ParticipatingVoters,SnapshotJson)
                VALUES(@id,@e,@eligible,@voted,@json)", connection, transaction))
        {
                insertArchive.Parameters.AddWithValue("@id", archive.Id);
                insertArchive.Parameters.AddWithValue("@e", oldElectionId);
                insertArchive.Parameters.AddWithValue("@eligible", archive.Eligible);
                insertArchive.Parameters.AddWithValue("@voted", archive.Voted);
                insertArchive.Parameters.Add("@json", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(archive, Store.JsonOptions);
                insertArchive.ExecuteNonQuery();
        }

        foreach (var position in newPositions)
        {
                using var command = new SqlCommand("INSERT dbo.Positions(PositionId,ElectionId,Title,Description,Program,MaxSelections,YearLevel,ShowInWorkspace) VALUES(@id,@e,@title,@description,@program,@limit,@year,@show)", connection, transaction);
                command.Parameters.AddWithValue("@id", position.Id);
                command.Parameters.AddWithValue("@e", newElectionId);
                command.Parameters.AddWithValue("@title", position.Title);
                command.Parameters.AddWithValue("@description", position.Description);
                command.Parameters.AddWithValue("@program", position.Program);
                command.Parameters.Add("@limit",SqlDbType.TinyInt).Value=(object?)position.MaxSelections ?? DBNull.Value;
                command.Parameters.Add("@year",SqlDbType.TinyInt).Value=(object?)position.YearLevel ?? DBNull.Value;
                command.Parameters.Add("@show",SqlDbType.Bit).Value=position.ShowInWorkspace;
                command.ExecuteNonQuery();
        }

        foreach (var candidate in newCandidates)
        {
                using var command = new SqlCommand("INSERT dbo.Candidates(CandidateId,ElectionId,PositionId,FullName,PhotoPath,AvatarColor,GroupDescription) VALUES(@id,@e,@position,@name,@photo,@avatar,@groupDescription)", connection, transaction);
                command.Parameters.AddWithValue("@id", candidate.Id);
                command.Parameters.AddWithValue("@e", newElectionId);
                command.Parameters.AddWithValue("@position", candidate.Pos);
                command.Parameters.AddWithValue("@name", candidate.Name);
                command.Parameters.AddWithValue("@photo", candidate.Photo);
                command.Parameters.AddWithValue("@avatar", candidate.Av);
                command.Parameters.Add("@groupDescription",SqlDbType.NVarChar,200).Value=candidate.GroupDescription;
                command.ExecuteNonQuery();
        }

        foreach (var voter in advanceSchoolYear ? nextVoters : Enumerable.Empty<Voter>())
        {
                using var command = new SqlCommand("UPDATE dbo.Students SET Section=@section, IsActive=@active WHERE StudentId=@id", connection, transaction);
                command.Parameters.AddWithValue("@section", voter.Section);
                command.Parameters.AddWithValue("@active", !string.Equals(voter.Status, "Graduated", StringComparison.OrdinalIgnoreCase));
                command.Parameters.AddWithValue("@id", voter.Id);
                command.ExecuteNonQuery();
        }

        transaction.Commit();

        db.ElectionId = newElectionId;
        db.Election = nextElection;
        db.Open = false;
        db.HasOpened = false;
        db.Positions = newPositions;
        db.Candidates = newCandidates;
        db.Voters = nextVoters;
        db.Votes.Clear();
        db.Archive.Add(archive);
    }

    private static ArchivedElection BuildArchive(Db db, ElectionTurnout turnout)
    {
        return new ArchivedElection
        {
            Id = "ARC-" + Guid.NewGuid().ToString("N")[..10],
            ElectionId = db.ElectionId,
            ElectionTrack = db.ElectionTrack,
            Type = db.Election.Type,
            Term = db.Election.Term,
            Start = db.Election.Start,
            End = db.Election.End,
            On = db.Open,
            Eligible = turnout.Eligible,
            Voted = turnout.Participated,
            ArchivedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            Results = db.Positions.Select(p => new ArchivedResult
            {
                Position = p.Title,
                Program = p.Program,
                Candidates = db.Candidates.Where(c => c.Pos == p.Id).Select(c => new ResultEntry
                {
                    Name = c.Name,
                    Votes = db.Votes.Count(v => v.Pos == p.Id && v.Cand == c.Id)
                }).ToList()
            }).ToList(),
            Snapshot = new Snapshot
            {
                ElectionId = db.ElectionId,
                Candidates = db.Candidates.Select(c => new Candidate { Id=c.Id, Pos=c.Pos, Name=c.Name, Av=c.Av, Photo=c.Photo, GroupDescription=c.GroupDescription }).ToList(),
                Voters = db.Voters.Select(v => new Voter { Id=v.Id, Name=v.Name, Last=v.Last, First=v.First, Middle=v.Middle, Suffix=v.Suffix, Pin=v.Pin, PinSalt=v.PinSalt?.ToArray(), PinHash=v.PinHash?.ToArray(), Section=v.Section, Status=v.Status, Voted=v.Voted }).ToList(),
                Votes = new(),
                Positions = db.Positions.Select(p => new Position { Id=p.Id, Title=p.Title, Description=p.Description, Program=p.Program, MaxSelections=p.MaxSelections, YearLevel=p.YearLevel, ShowInWorkspace=p.ShowInWorkspace }).ToList(),
                Election = new ElectionInfo { Type=db.Election.Type, Term=db.Election.Term, Start=db.Election.Start, End=db.Election.End,
                    StartTime=db.Election.StartTime,EndTime=db.Election.EndTime,VoterAudience=db.Election.VoterAudience },
                Open = db.Open,
                HasOpened = db.HasOpened
            }
        };
    }

    private static void Execute(SqlConnection connection, SqlTransaction transaction, string sql, params (string Name, SqlDbType Type, object Value)[] parameters)
    {
        using var command = new SqlCommand(sql, connection, transaction);
        foreach (var parameter in parameters) command.Parameters.Add(parameter.Name, parameter.Type).Value = parameter.Value;
        command.ExecuteNonQuery();
    }

    private static void RequireDraft(SqlConnection connection, SqlTransaction transaction, Guid electionId) =>
        RequireEditableBallot(connection, transaction, electionId, draftOnly: true);

    private static void RequireEditableBallot(SqlConnection connection, SqlTransaction transaction, Guid electionId, bool draftOnly = false)
    {
        using var command = new SqlCommand(@"SELECT 1 FROM dbo.Elections WITH (UPDLOCK,HOLDLOCK)
            WHERE ElectionId=@id AND IsCurrent=1 AND IsOpen=0
            AND DivisionBallotLocked=0 AND (@draftOnly=0 OR HasOpened=0)
            AND NOT EXISTS (SELECT 1 FROM dbo.Ballots WHERE ElectionId=@id)
            AND NOT EXISTS (SELECT 1 FROM dbo.VoterParticipation WHERE ElectionId=@id)", connection, transaction);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = electionId;
        command.Parameters.Add("@draftOnly", SqlDbType.Bit).Value = draftOnly;
        if (command.ExecuteScalar() is null)
            throw new InvalidOperationException("The ballot and roster can only be changed while voting is closed and no votes are recorded.");
    }

    private static bool IsFourthYear(string section) => Regex.IsMatch(section ?? "", @"(?<!\d)4(?:th)?(?=\s*(?:year|[A-Za-z]|$))", RegexOptions.IgnoreCase);

    private static string PromoteSection(string section)
    {
        return new Regex(@"(?<!\d)([1-3])(?:st|nd|rd)?(?=\s*(?:year|[A-Za-z]|$))", RegexOptions.IgnoreCase).Replace(section ?? "", match => (int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) + 1).ToString(CultureInfo.InvariantCulture), 1);
    }

    public bool AuthenticateStudent(string id, string pin)
    {
        using var connection = DatabaseConnection.CreateConnection();
        connection.Open();
        using var command = new SqlCommand("dbo.GetStudentCredential", connection) { CommandType = CommandType.StoredProcedure };
        command.Parameters.Add("@StudentId", SqlDbType.NVarChar, 50).Value = id;
        using var reader = command.ExecuteReader(CommandBehavior.SingleRow);
        return reader.Read() && reader.GetBoolean(2) && VerifyPassword(pin, (byte[])reader[0], (byte[])reader[1]);
    }

    public int AdministratorCount()
    {
        using var connection = DatabaseConnection.CreateConnection();
        connection.Open();
        using var command = new SqlCommand("SELECT COUNT_BIG(*) FROM dbo.Administrators WHERE IsActive=1", connection);
        return Convert.ToInt32(command.ExecuteScalar());
    }

    public List<ElectionResultRecord> GetResults(Guid electionId)
    {
        var results=new List<ElectionResultRecord>();
        using var connection=DatabaseConnection.CreateConnection();
        connection.Open();
        using var command=new SqlCommand("dbo.GetElectionResults",connection) { CommandType=CommandType.StoredProcedure };
        command.Parameters.Add("@ElectionId",SqlDbType.UniqueIdentifier).Value=electionId;
        using var reader=command.ExecuteReader();
        while(reader.Read()) results.Add(new ElectionResultRecord(reader.GetString(0),reader.GetString(1),reader.GetString(2),
            reader.IsDBNull(3)?null:reader.GetString(3),reader.IsDBNull(4)?null:reader.GetString(4),reader.GetInt32(5)));
        return results;
    }

    public ElectionTurnout GetTurnout(Guid electionId)
    {
        using var connection=DatabaseConnection.CreateConnection();connection.Open();
        return GetTurnout(connection, electionId);
    }

    public List<SchoolTurnout> GetSchoolTurnout(Guid electionId, bool byGrade)
    {
        using var connection = DatabaseConnection.CreateConnection();
        connection.Open();
        using var command = new SqlCommand(@"
            SELECT student.Cohort, grade.Level, COUNT(*), COUNT(v.StudentId)
            FROM dbo.Students s
            CROSS APPLY dbo.StudentVotingGroup(s.Section) student
            CROSS APPLY (VALUES (CASE WHEN @byGrade=1 THEN student.GradeLevel END)) grade(Level)
            LEFT JOIN dbo.VoterParticipation v ON v.StudentId=s.StudentId AND v.ElectionId=@id
            WHERE (student.Cohort IN (N'JHS',N'SHS') OR (@byGrade=0 AND student.Cohort=N'COLLEGE')) AND s.IsActive=1
              AND EXISTS (SELECT 1 FROM dbo.EligibleBallotPositions(@id,s.Section))
            GROUP BY student.Cohort,grade.Level
            ORDER BY student.Cohort,grade.Level;", connection);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = electionId;
        command.Parameters.Add("@byGrade", SqlDbType.Bit).Value = byGrade;
        using var reader = command.ExecuteReader();
        var rows = new List<SchoolTurnout>();
        while (reader.Read())
            rows.Add(new SchoolTurnout(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetInt32(1),
                reader.GetInt32(2), reader.GetInt32(3)));
        return rows;
    }

    private static ElectionTurnout GetTurnout(SqlConnection connection, Guid electionId, SqlTransaction? transaction = null)
    {
        using var command=new SqlCommand(@"SELECT
            (SELECT COUNT(*) FROM dbo.Students s WHERE s.IsActive=1
                AND EXISTS (SELECT 1 FROM dbo.EligibleBallotPositions(@id, s.Section))),
            (SELECT COUNT(*) FROM dbo.VoterParticipation WHERE ElectionId=@id)",connection,transaction);
        command.Parameters.Add("@id",SqlDbType.UniqueIdentifier).Value=electionId;
        using var reader=command.ExecuteReader(CommandBehavior.SingleRow);
        if(!reader.Read()) throw new InvalidOperationException("The turnout query returned no result.");
        return new ElectionTurnout(reader.GetInt32(0),reader.GetInt32(1));
    }

    public void RefreshVotingData(Db db)
    {
        using var connection=DatabaseConnection.CreateConnection();connection.Open();
        var participated=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using(var command=new SqlCommand("SELECT StudentId FROM dbo.VoterParticipation WHERE ElectionId=@id",connection))
        {command.Parameters.Add("@id",SqlDbType.UniqueIdentifier).Value=db.ElectionId;using var reader=command.ExecuteReader();while(reader.Read())participated.Add(reader.GetString(0));}
        foreach(var voter in db.Voters)voter.Voted=participated.Contains(voter.Id);
        db.Votes.Clear();
        using(var command=new SqlCommand("SELECT BallotId,PositionId,CandidateId FROM dbo.BallotSelections WHERE ElectionId=@id",connection))
        {command.Parameters.Add("@id",SqlDbType.UniqueIdentifier).Value=db.ElectionId;using var reader=command.ExecuteReader();while(reader.Read())db.Votes.Add(new Vote{BallotId=reader.GetGuid(0),Voter="",Pos=reader.GetString(1),Cand=reader.IsDBNull(2)?"":reader.GetString(2)});}
    }

    public HashSet<string> GetEligiblePositionIds(Guid electionId, string section)
    {
        using var connection = DatabaseConnection.CreateConnection();
        connection.Open();
        using var command = new SqlCommand(
            "SELECT PositionId FROM dbo.EligibleBallotPositions(@electionId, @section)", connection);
        command.Parameters.Add("@electionId", SqlDbType.UniqueIdentifier).Value = electionId;
        command.Parameters.Add("@section", SqlDbType.NVarChar, 80).Value = section;
        using var reader = command.ExecuteReader();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read()) ids.Add(reader.GetString(0));
        return ids;
    }

    public Dictionary<string,int> GetPositionElectorates(Guid electionId)
    {
        using var connection=DatabaseConnection.CreateConnection();
        connection.Open();
        using var command=new SqlCommand(@"
            SELECT position.PositionId,SUM(roster.StudentCount)
            FROM (SELECT Section,COUNT(*) StudentCount FROM dbo.Students WHERE IsActive=1 GROUP BY Section) roster
            CROSS APPLY dbo.EligibleBallotPositions(@id,roster.Section) position
            GROUP BY position.PositionId;",connection);
        command.Parameters.Add("@id",SqlDbType.UniqueIdentifier).Value=electionId;
        using var reader=command.ExecuteReader();
        var counts=new Dictionary<string,int>();
        while(reader.Read()) counts.Add(reader.GetString(0),reader.GetInt32(1));
        return counts;
    }

    public int CountEligiblePositionVoters(Guid electionId,string scope,int? yearLevel)
    {
        using var connection=DatabaseConnection.CreateConnection();
        connection.Open();
        using var command=new SqlCommand(@"
            SELECT COALESCE(SUM(roster.StudentCount),0)
            FROM dbo.Elections e
            CROSS JOIN (SELECT Section,COUNT(*) StudentCount FROM dbo.Students WHERE IsActive=1 GROUP BY Section) roster
            CROSS APPLY dbo.EligiblePositionVoter(e.VoterAudience,@scope,@yearLevel,roster.Section) voter
            WHERE e.ElectionId=@id;",connection);
        command.Parameters.Add("@id",SqlDbType.UniqueIdentifier).Value=electionId;
        command.Parameters.Add("@scope",SqlDbType.NVarChar,30).Value=scope;
        command.Parameters.Add("@yearLevel",SqlDbType.TinyInt).Value=(object?)yearLevel ?? DBNull.Value;
        return (int)command.ExecuteScalar()!;
    }

    /// <summary>Reads one student (with participation for the given election) directly from SQL Server.</summary>
    public Voter? LoadVoter(Guid electionId, string studentId)
    {
        using var connection = DatabaseConnection.CreateConnection();
        connection.Open();
        using var command = new SqlCommand(@"SELECT s.StudentId,s.LastName,s.FirstName,s.MiddleName,s.Suffix,s.Section,s.IsActive,s.PinSalt,s.PinHash,
             CONVERT(bit,CASE WHEN p.StudentId IS NULL THEN 0 ELSE 1 END),s.VotingDivision,COALESCE(CONVERT(int,s.GradeLevel),divisionInfo.GradeLevel),divisionInfo.ProgramCode
             FROM dbo.Students s CROSS APPLY dbo.StudentVotingGroup(s.Section) divisionInfo
             LEFT JOIN dbo.VoterParticipation p ON p.StudentId=s.StudentId AND p.ElectionId=@e
             WHERE s.StudentId=@s", connection);
        command.Parameters.Add("@e", SqlDbType.UniqueIdentifier).Value = electionId;
        command.Parameters.Add("@s", SqlDbType.NVarChar, 50).Value = studentId;
        using var reader = command.ExecuteReader(CommandBehavior.SingleRow);
        if (!reader.Read()) return null;
        var voter = new Voter { Id=reader.GetString(0),Last=reader.GetString(1),First=reader.GetString(2),Middle=reader.GetString(3),Suffix=reader.GetString(4),Section=reader.GetString(5),Status=reader.GetBoolean(6)?"Active":"Graduated",Pin="",PinSalt=(byte[])reader[7],PinHash=(byte[])reader[8],Voted=reader.GetBoolean(9),VotingDivision=reader.IsDBNull(10)?null:reader.GetString(10),GradeLevel=reader.IsDBNull(11)?null:reader.GetInt32(11),VotingProgramCode=reader.IsDBNull(12)?null:reader.GetString(12) };
        voter.Name = Logic.OriginalName(voter);
        return voter;
    }

    public bool AuthenticateAdministrator(string id, string password)
    {
        using var connection = DatabaseConnection.CreateConnection();
        connection.Open();
        return ReadAdministratorCredential(connection,id) is { } credential &&
            VerifyPassword(password,credential.Salt,credential.Hash);
    }

    private static (byte[] Salt,byte[] Hash)? ReadAdministratorCredential(SqlConnection connection,string id)
    {
        using var command = new SqlCommand("dbo.GetAdministratorCredential", connection) { CommandType = CommandType.StoredProcedure };
        command.Parameters.Add("@AdministratorId", SqlDbType.NVarChar, 50).Value = id;
        using var reader = command.ExecuteReader(CommandBehavior.SingleRow);
        return reader.Read() ? ((byte[])reader[0],(byte[])reader[1]) : null;
    }

    public void CreateAdministrator(string id, string password)
    {
        CreatePasswordHash(password, out var salt, out var hash);
        using var connection = DatabaseConnection.CreateConnection();
        connection.Open();
        using var transaction=connection.BeginTransaction(IsolationLevel.Serializable);
        using var command = new SqlCommand(@"IF EXISTS(SELECT 1 FROM dbo.Administrators WITH (UPDLOCK,HOLDLOCK) WHERE IsActive=1)
            THROW 51010,'An administrator account already exists.',1;
            INSERT dbo.Administrators(AdministratorId,DisplayName,PasswordSalt,PasswordHash)
            VALUES(@id,@name,@salt,@hash);", connection,transaction);
        command.Parameters.Add("@id", SqlDbType.NVarChar, 50).Value = id;
        command.Parameters.Add("@name", SqlDbType.NVarChar, 150).Value = id;
        command.Parameters.Add("@salt", SqlDbType.VarBinary, 32).Value = salt;
        command.Parameters.Add("@hash", SqlDbType.VarBinary, 64).Value = hash;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public void ResetAdministratorPassword(string id, string password)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("An administrator ID is required.", nameof(id));
        if (password.Length < 12) throw new ArgumentException("The password must be at least 12 characters.", nameof(password));

        using var connection = DatabaseConnection.CreateConnection();
        connection.Open();
        if (!UpdateAdministratorPassword(connection,id,password))
            throw new InvalidOperationException("No active administrator was found with that ID.");
    }

    public bool ChangeAdministratorPassword(string id,string currentPassword,string newPassword)
    {
        using var connection=DatabaseConnection.CreateConnection();
        connection.Open();
        if (ReadAdministratorCredential(connection,id) is not { } credential ||
            !VerifyPassword(currentPassword,credential.Salt,credential.Hash))
            return false;

        return UpdateAdministratorPassword(connection,id,newPassword,credential.Hash);
    }

    private static bool UpdateAdministratorPassword(SqlConnection connection,string id,string password,byte[]? previousHash=null)
    {
        CreatePasswordHash(password,out var salt,out var hash);
        using var command = new SqlCommand(@"UPDATE dbo.Administrators
            SET PasswordSalt=@salt, PasswordHash=@hash
            WHERE AdministratorId=@id AND IsActive=1
              AND (@previousHash IS NULL OR PasswordHash=@previousHash);", connection);
        command.Parameters.Add("@id", SqlDbType.NVarChar, 50).Value = id;
        command.Parameters.Add("@salt", SqlDbType.VarBinary, 32).Value = salt;
        command.Parameters.Add("@hash", SqlDbType.VarBinary, 64).Value = hash;
        command.Parameters.Add("@previousHash",SqlDbType.VarBinary,64).Value=(object?)previousHash ?? DBNull.Value;
        return command.ExecuteNonQuery()==1;
    }

    public Guid SubmitBallot(Guid electionId, VoterCodeSession access, IReadOnlyDictionary<string, string[]> choices)
    {
        var ballotId = Guid.NewGuid();
        using var connection = DatabaseConnection.CreateConnection();
        connection.Open();
        using var command = new SqlCommand("dbo.SubmitBallot", connection) { CommandType = CommandType.StoredProcedure };
        command.Parameters.Add("@ElectionId", SqlDbType.UniqueIdentifier).Value = electionId;
        command.Parameters.Add("@StudentId", SqlDbType.NVarChar, 50).Value = access.StudentId;
        command.Parameters.Add("@CodeId", SqlDbType.UniqueIdentifier).Value = access.CodeId;
        command.Parameters.Add("@BallotId", SqlDbType.UniqueIdentifier).Value = ballotId;
        var table = new DataTable();
        table.Columns.Add("PositionId", typeof(string));
        table.Columns.Add("CandidateId", typeof(string));
        foreach (var choice in choices)
        {
            var selected = choice.Value?.Where(candidate => !string.IsNullOrWhiteSpace(candidate))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? Array.Empty<string>();
            if (selected.Length == 0) table.Rows.Add(choice.Key, DBNull.Value);
            else foreach (var candidate in selected) table.Rows.Add(choice.Key, candidate);
        }
        var parameter = command.Parameters.AddWithValue("@Selections", table);
        parameter.SqlDbType = SqlDbType.Structured;
        parameter.TypeName = "dbo.BallotSelectionInput";
        command.ExecuteNonQuery();
        return ballotId;
    }

    public int GetCurrentVoteCount(Guid electionId)
    {
        using var connection = DatabaseConnection.CreateConnection();
        connection.Open();
        using var command = new SqlCommand("SELECT COUNT_BIG(*) FROM dbo.VoterParticipation p JOIN dbo.Elections e ON e.ElectionId=p.ElectionId WHERE p.ElectionId=@id AND e.IsCurrent=1", connection);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = electionId;
        return Convert.ToInt32(command.ExecuteScalar());
    }

    public void DeleteCandidate(Guid electionId,string candidateId)
    {
        using var connection=DatabaseConnection.CreateConnection(); connection.Open();
        using var transaction=connection.BeginTransaction();
        RequireClosedForCandidateRemoval(connection, transaction, electionId);
        using(var q=new SqlCommand(@"IF EXISTS (SELECT 1 FROM dbo.BallotSelections WHERE ElectionId=@e AND CandidateId=@c)
                THROW 51027, 'This candidate has recorded votes and cannot be removed. Archive this election to start a new one.', 1;
                DELETE dbo.Candidates WHERE ElectionId=@e AND CandidateId=@c;",connection,transaction))
        {q.Parameters.Add("@e",SqlDbType.UniqueIdentifier).Value=electionId;q.Parameters.Add("@c",SqlDbType.NVarChar,50).Value=candidateId;q.ExecuteNonQuery();}
        transaction.Commit();
    }

    public void DeleteCandidatesForPosition(Guid electionId, string positionTitle)
    {
        using var connection=DatabaseConnection.CreateConnection(); connection.Open();
        using var transaction=connection.BeginTransaction();
        RequireClosedForCandidateRemoval(connection, transaction, electionId);
        using var command=new SqlCommand(@"IF EXISTS
                (
                    SELECT 1 FROM dbo.BallotSelections s
                    INNER JOIN dbo.Positions p ON p.ElectionId=s.ElectionId AND p.PositionId=s.PositionId
                    WHERE s.ElectionId=@e AND p.Title=@title AND s.CandidateId IS NOT NULL
                )
                    THROW 51027, 'This position has candidates with recorded votes. Remove only candidates with zero votes.', 1;
                DELETE c FROM dbo.Candidates c
                INNER JOIN dbo.Positions p ON p.ElectionId=c.ElectionId AND p.PositionId=c.PositionId
                WHERE c.ElectionId=@e AND p.Title=@title;",connection,transaction);
        command.Parameters.Add("@e",SqlDbType.UniqueIdentifier).Value=electionId;
        command.Parameters.Add("@title",SqlDbType.NVarChar,200).Value=positionTitle.Trim();
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private static void RequireClosedForCandidateRemoval(SqlConnection connection, SqlTransaction transaction, Guid electionId)
    {
        using var command=new SqlCommand(@"SELECT 1 FROM dbo.Elections WITH (UPDLOCK,HOLDLOCK)
            WHERE ElectionId=@id AND IsCurrent=1 AND IsOpen=0;",connection,transaction);
        command.Parameters.Add("@id",SqlDbType.UniqueIdentifier).Value=electionId;
        if(command.ExecuteScalar() is null)
            throw new InvalidOperationException("Close the current election before removing a candidate.");
    }

    public void DeleteVoter(Guid electionId,string studentId)
    {
        using var connection=DatabaseConnection.CreateConnection(); connection.Open();
        using var transaction=connection.BeginTransaction();
        RequireEditableBallot(connection, transaction, electionId);
        using var command=new SqlCommand(@"IF EXISTS (SELECT 1 FROM dbo.VoterParticipation WHERE StudentId=@s)
                    OR EXISTS (SELECT 1 FROM dbo.ElectionVotingCodes WHERE StudentId=@s)
                    OR EXISTS (SELECT 1 FROM dbo.ElectionAccessCodes WHERE StudentId=@s)
                    UPDATE dbo.Students SET IsActive=0 WHERE StudentId=@s;
                ELSE DELETE FROM dbo.Students WHERE StudentId=@s;",connection,transaction);
        command.Parameters.Add("@s",SqlDbType.NVarChar,50).Value=studentId;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    public void GraduateVoters(Guid electionId,IReadOnlyCollection<string> studentIds)
    {
        using var connection=DatabaseConnection.CreateConnection();
        connection.Open();
        using var transaction=connection.BeginTransaction(IsolationLevel.Serializable);
        RequireRosterClosed(connection,transaction,electionId);
        var students=new DataTable();
        students.Columns.Add("StudentId",typeof(string));
        foreach (var id in studentIds) students.Rows.Add(id);
        using var command=new SqlCommand(@"SET NOCOUNT ON;
            UPDATE s SET IsActive=0
            FROM dbo.Students s JOIN @students selected ON selected.StudentId=s.StudentId
            WHERE s.IsActive=1;
            SELECT @@ROWCOUNT;",connection,transaction);
        var parameter=command.Parameters.Add("@students",SqlDbType.Structured);
        parameter.TypeName="dbo.StudentIdInput";
        parameter.Value=students;
        if ((int)command.ExecuteScalar()! != studentIds.Count)
            throw new InvalidOperationException("The selected students changed. Review the roster and select active students again.");
        transaction.Commit();
    }

    public void HidePosition(Guid electionId,string positionId)
    {
        using var connection=DatabaseConnection.CreateConnection(); connection.Open();
        using var transaction=connection.BeginTransaction();
        RequireEditableBallot(connection, transaction, electionId);
        using(var q=new SqlCommand(@"IF EXISTS (SELECT 1 FROM dbo.Candidates WHERE ElectionId=@e AND PositionId=@p)
                THROW 51026, 'Remove this position''s candidates before hiding it from the ballot.', 1;
                UPDATE dbo.Positions SET ShowInWorkspace=0 WHERE ElectionId=@e AND PositionId=@p;",connection,transaction))
        {q.Parameters.Add("@e",SqlDbType.UniqueIdentifier).Value=electionId;q.Parameters.Add("@p",SqlDbType.NVarChar,50).Value=positionId;q.ExecuteNonQuery();}
        transaction.Commit();
    }

    public void DeleteElection(Guid electionId)
    {
        using var connection=DatabaseConnection.CreateConnection();
        connection.Open();
        using var transaction=connection.BeginTransaction(IsolationLevel.Serializable);
        Execute(connection,transaction,@"
            IF NOT EXISTS (SELECT 1 FROM dbo.Elections WITH (UPDLOCK,HOLDLOCK)
                WHERE ElectionId=@id AND IsCurrent=1 AND IsOpen=0)
                THROW 51032, 'Close voting before deleting the election, or reload Settings if it has changed.', 1;
            IF EXISTS (SELECT 1 FROM dbo.ElectionArchives WHERE ElectionId=@id)
                THROW 51033, 'This election has an archive and cannot be deleted from Settings.', 1;
            DELETE FROM dbo.BallotSelections WHERE ElectionId=@id;
            DELETE FROM dbo.Ballots WHERE ElectionId=@id;
            DELETE FROM dbo.VoterParticipation WHERE ElectionId=@id;
            DELETE FROM dbo.ElectionAccessCodes WHERE ElectionId=@id;
            DELETE FROM dbo.ElectionVotingCodes WHERE ElectionId=@id;
            DELETE FROM dbo.Candidates WHERE ElectionId=@id;
            DELETE FROM dbo.Positions WHERE ElectionId=@id;
            DELETE FROM dbo.Elections WHERE ElectionId=@id;",
            ("@id",SqlDbType.UniqueIdentifier,electionId));
        transaction.Commit();
    }

    public void DeleteArchive(string archiveId)
    {
        using var connection=DatabaseConnection.CreateConnection();connection.Open();
        using var command=new SqlCommand("DELETE dbo.ElectionArchives WHERE ArchiveId=@id",connection);
        command.Parameters.Add("@id",SqlDbType.NVarChar,50).Value=archiveId;
        command.ExecuteNonQuery();
    }

    private static Guid? FindCurrentElection(SqlConnection connection)
    {
        using var command = new SqlCommand("SELECT TOP(1) ElectionId FROM dbo.Elections WHERE IsCurrent=1 ORDER BY CreatedAt", connection);
        var value = command.ExecuteScalar();
        return value == null || value == DBNull.Value ? null : (Guid)value;
    }

    private static Db LoadLegacyOrNew()
    {
        var path = AppPaths.DataFile;
        if (!File.Exists(path)) return new Db();
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var legacy = JsonSerializer.Deserialize<Db>(stream, Store.JsonOptions) ?? new Db();
            Store.Normalize(legacy);
            return legacy;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("The existing election data could not be migrated to SQL Server.", ex);
        }
    }

    private static void PersistInitial(SqlConnection connection, Db db)
    {
        using var transaction = connection.BeginTransaction(IsolationLevel.Serializable);
        using (var command = new SqlCommand(@"INSERT dbo.Elections(ElectionId,ElectionType,Term,StartDate,EndDate,StartTime,EndTime,IsOpen,IsCurrent,HasOpened,ElectionSeriesId)
              VALUES(@id,@type,@term,@start,@end,@startTime,@endTime,@open,1,@open,@id)", connection, transaction))
        {
                command.Parameters.AddWithValue("@id", db.ElectionId);
                command.Parameters.AddWithValue("@type", db.Election.Type);
                command.Parameters.AddWithValue("@term", db.Election.Term);
                AddElectionSchedule(command,db.Election);
                command.Parameters.AddWithValue("@open", db.Open);
                command.ExecuteNonQuery();
        }
        SyncPositions(connection, transaction, db);
        SyncCandidates(connection, transaction, db);
        SyncStudents(connection, transaction, db);
        if (db.Votes.Count != 0) MigrateLegacyVotes(connection, transaction, db);
        foreach(var archive in db.Archive)
                if(archive.ElectionId==Guid.Empty) archive.ElectionId=db.ElectionId;
        SyncArchives(connection, transaction, db);
        transaction.Commit();
    }

    private static Db ReadElection(SqlConnection connection, Guid electionId, SqlTransaction? transaction = null)
    {
        var db = new Db { ElectionId = electionId };
        using (var command = new SqlCommand(@"SELECT e.ElectionType,e.Term,e.StartDate,e.EndDate,e.IsOpen,e.HasOpened,
            e.VoterAudience,e.ElectionTrack,e.ElectionSeriesId,
            (SELECT MIN(s.CreatedAt) FROM dbo.Elections s WHERE s.ElectionSeriesId=e.ElectionSeriesId),e.StartTime,e.EndTime
            FROM dbo.Elections e WHERE e.ElectionId=@id", connection, transaction))
        {
            command.Parameters.AddWithValue("@id", electionId);
            using var reader = command.ExecuteReader();
            if (!reader.Read()) throw new InvalidOperationException("The active election record was not found.");
            db.Election = new ElectionInfo { Type=reader.GetString(0), Term=reader.GetString(1), Start=DateText(reader,2), End=DateText(reader,3),
                StartTime=TimeText(reader,10),EndTime=TimeText(reader,11),VoterAudience=reader.GetString(6) };
            db.Open = reader.GetBoolean(4);
            db.HasOpened = reader.GetBoolean(5);
            db.ElectionTrack = reader.GetString(7);
            db.ElectionSeriesId = reader.GetGuid(8);
            db.SeriesCreatedAt = reader.GetDateTime(9);
        }
        using (var command = new SqlCommand(@"SELECT PositionId,Title,Description,Program,MaxSelections,YearLevel,ShowInWorkspace
            FROM dbo.Positions WHERE ElectionId=@id", connection, transaction))
        {
            command.Parameters.AddWithValue("@id", electionId);
            using var reader=command.ExecuteReader();
            while(reader.Read()) db.Positions.Add(new Position { Id=reader.GetString(0),Title=reader.GetString(1),Description=reader.GetString(2),Program=reader.GetString(3),MaxSelections=reader.IsDBNull(4)?null:reader.GetByte(4),YearLevel=reader.IsDBNull(5)?null:reader.GetByte(5),ShowInWorkspace=reader.GetBoolean(6) });
        }
        using (var command = new SqlCommand("SELECT CandidateId,PositionId,FullName,AvatarColor,PhotoPath,GroupDescription FROM dbo.Candidates WHERE ElectionId=@id ORDER BY FullName", connection, transaction))
        {
            command.Parameters.AddWithValue("@id", electionId);
            using var reader=command.ExecuteReader();
            while(reader.Read()) db.Candidates.Add(new Candidate { Id=reader.GetString(0),Pos=reader.GetString(1),Name=reader.GetString(2),Av=reader.GetInt32(3),Photo=reader.GetString(4),GroupDescription=reader.GetString(5) });
        }
        db.Positions = Logic.OrderPositions(db.Positions);
        db.Voters = ReadVoters(connection, electionId, transaction);
        using (var command = new SqlCommand("SELECT BallotId,PositionId,CandidateId FROM dbo.BallotSelections WHERE ElectionId=@id", connection, transaction))
        {
            command.Parameters.AddWithValue("@id", electionId);
            using var reader=command.ExecuteReader();
            while(reader.Read()) db.Votes.Add(new Vote { BallotId=reader.GetGuid(0),Voter="",Pos=reader.GetString(1),Cand=reader.IsDBNull(2)?"":reader.GetString(2) });
        }
        return db;
    }

    public List<ArchivedElection> ReadArchives()
    {
        using var connection=DatabaseConnection.CreateConnection();
        connection.Open();
        var elections=new Dictionary<Guid,(string Track,string Type,string Term,string Audience,Guid Series)>();
        using (var electionCommand=new SqlCommand(
            "SELECT ElectionId,ElectionTrack,ElectionType,Term,VoterAudience,ElectionSeriesId FROM dbo.Elections",connection) { CommandTimeout=8 })
        using (var electionReader=electionCommand.ExecuteReader())
            while (electionReader.Read())
                elections[electionReader.GetGuid(0)]=(electionReader.GetString(1),electionReader.GetString(2),electionReader.GetString(3),electionReader.GetString(4),electionReader.GetGuid(5));

        var archives=new List<ArchivedElection>();
        using var command = new SqlCommand(@"
            SELECT ArchiveId,ElectionId,ArchivedAt,EligibleVoters,ParticipatingVoters,PublishedAt
            FROM dbo.ElectionArchives ORDER BY ArchivedAt,ArchiveId", connection) { CommandTimeout=8 };
        using var reader=command.ExecuteReader();
        while(reader.Read())
        {
            var electionId=reader.GetGuid(1);
            var (track,type,term,audience,series)=elections.GetValueOrDefault(electionId,("","Archived election","","",Guid.Empty));
            archives.Add(new ArchivedElection
            {
                Id=reader.GetString(0), ElectionId=electionId,
                ArchivedAt=reader.GetDateTime(2).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                Eligible=reader.GetInt32(3), Voted=reader.GetInt32(4), Published=!reader.IsDBNull(5),
                ElectionTrack=track, Type=type, Term=term, VoterAudience=audience, ElectionSeriesId=series
            });
        }
        return archives;
    }

    public List<ArchivedResult> ReadArchivedResults(string archiveId)
    {
        using var connection=DatabaseConnection.CreateConnection();
        connection.Open();
        using var command=new SqlCommand(@"
            SELECT COALESCE(JSON_QUERY(SnapshotJson,N'$.Results'),JSON_QUERY(SnapshotJson,N'$.results'))
            FROM dbo.ElectionArchives WHERE ArchiveId=@id;",connection) { CommandTimeout=8 };
        command.Parameters.Add("@id",SqlDbType.NVarChar,50).Value=archiveId;
        using var reader=command.ExecuteReader(CommandBehavior.SingleRow);
        return reader.Read() ? ReadArchiveResults(reader,0) : [];
    }

    public Snapshot? ReadArchiveSnapshot(string archiveId)
    {
        using var connection=DatabaseConnection.CreateConnection();
        connection.Open();
        using var command=new SqlCommand(@"
            SELECT COALESCE(JSON_QUERY(SnapshotJson,N'$.Snapshot'),JSON_QUERY(SnapshotJson,N'$.snapshot'))
            FROM dbo.ElectionArchives WHERE ArchiveId=@id AND PublishedAt IS NULL;",connection);
        command.Parameters.Add("@id",SqlDbType.NVarChar,50).Value=archiveId;
        return command.ExecuteScalar() is string json ? JsonSerializer.Deserialize<Snapshot>(json,Store.JsonOptions) : null;
    }

    private static List<ArchivedResult> ReadArchiveResults(SqlDataReader reader,int column) =>
        reader.IsDBNull(column) ? [] : JsonSerializer.Deserialize<List<ArchivedResult>>(reader.GetString(column),Store.JsonOptions) ?? [];

    public List<Voter> ReadVoters(Guid electionId)
    {
        using var connection = DatabaseConnection.CreateConnection();
        connection.Open();
        return ReadVoters(connection, electionId);
    }

    private static List<Voter> ReadVoters(SqlConnection connection, Guid electionId, SqlTransaction? transaction = null)
    {
        using var command = new SqlCommand(@"
            SELECT s.StudentId,s.LastName,s.FirstName,s.MiddleName,s.Suffix,s.Section,s.IsActive,s.PinSalt,s.PinHash,
                CONVERT(bit,CASE WHEN p.StudentId IS NULL THEN 0 ELSE 1 END) AS Voted,s.VotingDivision,s.GradeLevel
            FROM dbo.Students s
            LEFT LOOP JOIN dbo.VoterParticipation p ON p.StudentId=s.StudentId AND p.ElectionId=@id
            ORDER BY s.StudentId OPTION (MAXDOP 1);",connection,transaction);
        command.Parameters.Add("@id",SqlDbType.UniqueIdentifier).Value=electionId;
        var voters = new List<Voter>();
        using (var reader=command.ExecuteReader())
        {
            while(reader.Read())
            {
                var voter=new Voter { Id=reader.GetString(0),Last=reader.GetString(1),First=reader.GetString(2),Middle=reader.GetString(3),Suffix=reader.GetString(4),Section=reader.GetString(5),Status=reader.GetBoolean(6)?"Active":"Graduated",Pin="",PinSalt=(byte[])reader[7],PinHash=(byte[])reader[8],Voted=reader.GetBoolean(9),VotingDivision=reader.IsDBNull(10)?null:reader.GetString(10),GradeLevel=reader.IsDBNull(11)?null:reader.GetByte(11) };
                voter.Name=Logic.OriginalName(voter);
                voters.Add(voter);
            }
        }
        if (voters.Count==0) return voters;

        // Parse each section once instead of sorting the roster with a SQL join to the parsed groups.
        using var classify=new SqlCommand(@"
            SELECT sections.value,info.GradeLevel,info.ProgramCode,info.CollegeYearLevel
            FROM OPENJSON(@sections) sections
            CROSS APPLY dbo.StudentVotingGroup(CONVERT(nvarchar(80),sections.value)) info
            OPTION (MAXDOP 1);",connection,transaction);
        classify.Parameters.Add("@sections",SqlDbType.NVarChar,-1).Value=
            JsonSerializer.Serialize(voters.Select(voter=>voter.Section).Distinct(StringComparer.Ordinal));
        var groups=new Dictionary<string,(int? Grade,string? Program,int? Year)>(StringComparer.Ordinal);
        using (var reader=classify.ExecuteReader())
        {
            while (reader.Read())
            {
                groups.Add(reader.GetString(0),(reader.IsDBNull(1)?null:reader.GetInt32(1),
                    reader.IsDBNull(2)?null:reader.GetString(2),reader.IsDBNull(3)?null:reader.GetInt32(3)));
            }
        }
        foreach (var voter in voters)
        {
            var group=groups[voter.Section];
            voter.GradeLevel??=group.Grade;
            voter.VotingProgramCode=group.Program;
            voter.CollegeYearLevel=group.Year;
        }
        return voters;
    }

    public void AddCandidate(Guid electionId, Candidate candidate, Position? newPosition) =>
        AddCandidates(electionId, [candidate], newPosition);

    public List<string> ReadElectionParties(Guid electionId)
    {
        using var connection=DatabaseConnection.CreateConnection();
        connection.Open();
        using var command=new SqlCommand("SELECT Name FROM dbo.ElectionParties WHERE ElectionId=@id ORDER BY Name",connection);
        command.Parameters.Add("@id",SqlDbType.UniqueIdentifier).Value=electionId;
        using var reader=command.ExecuteReader();
        var parties=new List<string>();
        while(reader.Read()) parties.Add(reader.GetString(0));
        return parties;
    }

    public void AddElectionParty(Guid electionId,string name)
    {
        using var connection=DatabaseConnection.CreateConnection();
        connection.Open();
        using var transaction=connection.BeginTransaction(IsolationLevel.Serializable);
        RequireEditableBallot(connection,transaction,electionId);
        Execute(connection,transaction,@"
            IF EXISTS (SELECT 1 FROM dbo.ElectionParties WITH (UPDLOCK,HOLDLOCK)
                WHERE ElectionId=@id AND UPPER(Name)=UPPER(@name))
                THROW 51030, 'A party with that name already exists in this election.', 1;
            INSERT dbo.ElectionParties(ElectionId,Name) VALUES(@id,@name);",
            ("@id",SqlDbType.UniqueIdentifier,electionId), ("@name",SqlDbType.NVarChar,name));
        transaction.Commit();
    }

    public void RemoveElectionParty(Guid electionId,string name)
    {
        using var connection=DatabaseConnection.CreateConnection();
        connection.Open();
        using var transaction=connection.BeginTransaction(IsolationLevel.Serializable);
        RequireEditableBallot(connection,transaction,electionId);
        Execute(connection,transaction,@"
            DELETE FROM dbo.ElectionParties WHERE ElectionId=@id AND UPPER(Name)=UPPER(@name);
            IF @@ROWCOUNT=0 THROW 51031, 'Party not found in this election.', 1;
            UPDATE dbo.Candidates SET GroupDescription=N''
                WHERE ElectionId=@id AND UPPER(GroupDescription)=UPPER(@name);",
            ("@id",SqlDbType.UniqueIdentifier,electionId), ("@name",SqlDbType.NVarChar,name));
        transaction.Commit();
    }

    public void ImportCandidates(Guid electionId, IReadOnlyList<Candidate> candidates) =>
        AddCandidates(electionId, candidates, null, importing: true);

    private static void AddCandidates(Guid electionId, IReadOnlyList<Candidate> candidates, Position? newPosition, bool importing = false)
    {
        using var connection = DatabaseConnection.CreateConnection();
        connection.Open();
        using var transaction = connection.BeginTransaction(IsolationLevel.Serializable);
        RequireEditableBallot(connection, transaction, electionId);
        if (newPosition is not null) SavePosition(connection, transaction, electionId, newPosition);
        if (importing)
        {
            using var duplicate = new SqlCommand(@"SELECT 1 FROM dbo.Candidates
                WHERE ElectionId=@id AND PositionId=@position AND UPPER(FullName)=UPPER(@name);", connection, transaction);
            duplicate.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = electionId;
            var position = duplicate.Parameters.Add("@position", SqlDbType.NVarChar, 50);
            var name = duplicate.Parameters.Add("@name", SqlDbType.NVarChar, 200);
            foreach (var candidate in candidates)
            {
                position.Value = candidate.Pos;
                name.Value = candidate.Name;
                if (duplicate.ExecuteScalar() is not null)
                    throw new InvalidOperationException($"{candidate.Name} is already listed for that position. No candidates were imported.");
                SaveCandidate(connection, transaction, electionId, candidate);
            }
        }
        else
        {
            foreach (var candidate in candidates) SaveCandidate(connection, transaction, electionId, candidate);
        }
        transaction.Commit();
    }

    private static void SyncPositions(SqlConnection c, SqlTransaction t, Db db)
    {
        foreach (var position in db.Positions) SavePosition(c, t, db.ElectionId, position);
    }

    private static void SavePosition(SqlConnection c, SqlTransaction t, Guid electionId, Position p)
    {
        using var q = new SqlCommand("dbo.UpsertPosition", c, t) { CommandType = CommandType.StoredProcedure };
        q.Parameters.AddWithValue("@PositionId", p.Id);
        q.Parameters.AddWithValue("@ElectionId", electionId);
        q.Parameters.AddWithValue("@Title", p.Title);
        q.Parameters.AddWithValue("@Description", p.Description);
        q.Parameters.AddWithValue("@Program", p.Program);
        q.Parameters.Add("@MaxSelections", SqlDbType.TinyInt).Value = (object?)p.MaxSelections ?? DBNull.Value;
        q.Parameters.Add("@YearLevel", SqlDbType.TinyInt).Value = (object?)p.YearLevel ?? DBNull.Value;
        q.Parameters.Add("@ShowInWorkspace",SqlDbType.Bit).Value=p.ShowInWorkspace;
        q.ExecuteNonQuery();
    }

    private static void SyncCandidates(SqlConnection c, SqlTransaction t, Db db)
    {
        foreach (var candidate in db.Candidates) SaveCandidate(c, t, db.ElectionId, candidate);
    }

    private static void SaveCandidate(SqlConnection c, SqlTransaction t, Guid electionId, Candidate candidate)
    {
        using var q = new SqlCommand("dbo.UpsertCandidate", c, t) { CommandType = CommandType.StoredProcedure };
        q.Parameters.AddWithValue("@CandidateId", candidate.Id);
        q.Parameters.AddWithValue("@ElectionId", electionId);
        q.Parameters.AddWithValue("@PositionId", candidate.Pos);
        q.Parameters.AddWithValue("@FullName", candidate.Name);
        q.Parameters.AddWithValue("@AvatarColor", candidate.Av);
        q.Parameters.AddWithValue("@PhotoPath", candidate.Photo);
        q.Parameters.Add("@GroupDescription", SqlDbType.NVarChar, 200).Value = candidate.GroupDescription;
        q.ExecuteNonQuery();
    }

    private static void SyncStudents(SqlConnection c, SqlTransaction t, Db db)
    {
        UpsertStudents(c,t,db.Voters);

        var participants=new DataTable();
        participants.Columns.Add("StudentId",typeof(string));
        foreach(var v in db.Voters.Where(v=>v.Voted)) participants.Rows.Add(v.Id);
        using var q=new SqlCommand("dbo.SyncParticipation",c,t) {CommandType=CommandType.StoredProcedure};
        q.Parameters.Add("@ElectionId",SqlDbType.UniqueIdentifier).Value=db.ElectionId;
        var parameter=q.Parameters.AddWithValue("@Participants",participants);
        parameter.SqlDbType=SqlDbType.Structured;
        parameter.TypeName="dbo.StudentIdInput";
        q.ExecuteNonQuery();
    }

    internal void AddVoter(Guid electionId,Voter voter)
    {
        using var connection=DatabaseConnection.CreateConnection();
        connection.Open();
        using var transaction=connection.BeginTransaction(IsolationLevel.Serializable);
        RequireRosterClosed(connection,transaction,electionId);
        using var existing=new SqlCommand("SELECT 1 FROM dbo.Students WITH (UPDLOCK,HOLDLOCK) WHERE StudentId=@id",connection,transaction);
        existing.Parameters.Add("@id",SqlDbType.NVarChar,50).Value=voter.Id;
        if (existing.ExecuteScalar() is not null)
            throw new InvalidOperationException("That student ID already exists.");
        UpsertStudents(connection,transaction,new[] { voter });
        transaction.Commit();
    }

    private static void RequireNoCurrentElection(SqlConnection connection,SqlTransaction transaction)
    {
        using var command=new SqlCommand("SELECT TOP (1) 1 FROM dbo.Elections WITH (UPDLOCK,HOLDLOCK) WHERE IsCurrent=1",connection,transaction);
        if (command.ExecuteScalar() is not null)
            throw new InvalidOperationException("An election has been created. Reload the Voters page and try again.");
    }

    private static void RequireRosterClosed(SqlConnection connection,SqlTransaction transaction,Guid? electionId=null)
    {
        using var check=new SqlCommand(@"SELECT ElectionId,IsOpen
            FROM dbo.Elections WITH (UPDLOCK,HOLDLOCK) WHERE IsCurrent=1;",connection,transaction);
        using var reader=check.ExecuteReader();
        var found=electionId is null;
        var hasElection=false;
        while (reader.Read())
        {
            hasElection=true;
            if (reader.GetBoolean(1))
                throw new InvalidOperationException("Close voting in all elections before changing the shared voter roster.");
            found|=reader.GetGuid(0)==electionId;
        }
        if (!found && (electionId!=Guid.Empty || hasElection))
            throw new InvalidOperationException("The election changed. Reload the Voters page and try again.");
    }

    private static void UpsertStudents(SqlConnection c,SqlTransaction t,IReadOnlyCollection<Voter> voters)
    {
        Parallel.ForEach(voters.Where(v=>!string.IsNullOrEmpty(v.Pin)),
            new ParallelOptions { MaxDegreeOfParallelism=Math.Max(1,Environment.ProcessorCount) }, v =>
            {
                CreatePasswordHash(v.Pin,out var salt,out var hash);
                v.PinSalt=salt; v.PinHash=hash; v.Pin="";
            });
        var students=new DataTable();
        students.Columns.Add("StudentId",typeof(string)); students.Columns.Add("LastName",typeof(string));
        students.Columns.Add("FirstName",typeof(string)); students.Columns.Add("MiddleName",typeof(string));
        students.Columns.Add("Suffix",typeof(string)); students.Columns.Add("Section",typeof(string));
        students.Columns.Add("IsActive",typeof(bool)); students.Columns.Add("PinSalt",typeof(byte[])); students.Columns.Add("PinHash",typeof(byte[]));
        foreach(var v in voters)
        {
            if(v.PinSalt==null || v.PinHash==null)
                throw new InvalidOperationException($"A secure PIN must be set for student {v.Id} before saving.");
            students.Rows.Add(v.Id,v.Last,v.First,v.Middle,v.Suffix,v.Section,
                !string.Equals(v.Status,"Graduated",StringComparison.OrdinalIgnoreCase),v.PinSalt,v.PinHash);
        }
        using(var q=new SqlCommand("dbo.UpsertStudents",c,t) {CommandType=CommandType.StoredProcedure})
        {var parameter=q.Parameters.AddWithValue("@Students",students);parameter.SqlDbType=SqlDbType.Structured;parameter.TypeName="dbo.StudentInput";q.ExecuteNonQuery();}

    }

    private static void SyncArchives(SqlConnection c, SqlTransaction t, Db db)
    {
        foreach(var a in db.Archive)
        using(var q=new SqlCommand(@"IF EXISTS(SELECT 1 FROM dbo.ElectionArchives WHERE ArchiveId=@id)
            UPDATE dbo.ElectionArchives SET EligibleVoters=@eligible,ParticipatingVoters=@voted,SnapshotJson=@json WHERE ArchiveId=@id;
            ELSE INSERT dbo.ElectionArchives(ArchiveId,ElectionId,EligibleVoters,ParticipatingVoters,SnapshotJson)
              VALUES(@id,@e,@eligible,@voted,@json);",c,t))
        {
            q.Parameters.AddWithValue("@id",a.Id); q.Parameters.AddWithValue("@e",a.ElectionId==Guid.Empty?db.ElectionId:a.ElectionId); q.Parameters.AddWithValue("@eligible",a.Eligible);
            q.Parameters.AddWithValue("@voted",a.Voted); q.Parameters.Add("@json",SqlDbType.NVarChar,-1).Value=JsonSerializer.Serialize(a,Store.JsonOptions); q.ExecuteNonQuery();
        }
    }

    private static void PrepareCurrentElection(SqlConnection c, SqlTransaction t, Db db)
    {
        bool exists; bool isCurrent; string oldType=""; string oldTerm="";
        using(var q=new SqlCommand("SELECT IsCurrent,ElectionType,Term FROM dbo.Elections WHERE ElectionId=@id",c,t))
        {
            q.Parameters.AddWithValue("@id",db.ElectionId);
            using var r=q.ExecuteReader(); exists=r.Read();
            if(exists){isCurrent=r.GetBoolean(0);oldType=r.GetString(1);oldTerm=r.GetString(2);} else isCurrent=false;
        }
        if(exists && !isCurrent)
        {
            using var q=new SqlCommand("UPDATE dbo.Elections SET IsCurrent=0 WHERE IsCurrent=1 AND ElectionSeriesId=(SELECT ElectionSeriesId FROM dbo.Elections WHERE ElectionId=@id); UPDATE dbo.Elections SET IsCurrent=1 WHERE ElectionId=@id",c,t);
            q.Parameters.AddWithValue("@id",db.ElectionId); q.ExecuteNonQuery();
            UpdateElection(c,t,db); return;
        }
        bool archivedCurrent = db.Archive.Any(a=>a.ElectionId==db.ElectionId && a.Type==oldType && a.Term==oldTerm);
        if(exists && isCurrent && archivedCurrent && (oldType!=db.Election.Type || oldTerm!=db.Election.Term))
        {
            using(var q=new SqlCommand("UPDATE dbo.Elections SET IsCurrent=0,IsOpen=0 WHERE ElectionId=@id",c,t))
            {q.Parameters.AddWithValue("@id",db.ElectionId);q.ExecuteNonQuery();}
            db.ElectionId=Guid.NewGuid();
            using(var q=new SqlCommand("INSERT dbo.Elections(ElectionId,ElectionType,Term,StartDate,EndDate,StartTime,EndTime,IsOpen,IsCurrent,ElectionSeriesId,ElectionTrack,VoterAudience) VALUES(@id,@type,@term,@start,@end,@startTime,@endTime,@open,1,@series,@track,@audience)",c,t))
            {q.Parameters.AddWithValue("@id",db.ElectionId);q.Parameters.AddWithValue("@type",db.Election.Type);q.Parameters.AddWithValue("@term",db.Election.Term);AddElectionSchedule(q,db.Election);q.Parameters.AddWithValue("@open",db.Open);q.Parameters.AddWithValue("@series",db.ElectionSeriesId);q.Parameters.AddWithValue("@track",db.ElectionTrack);q.Parameters.AddWithValue("@audience",db.Election.VoterAudience);q.ExecuteNonQuery();}
            foreach(var a in db.Archive.Where(a=>a.ElectionId==Guid.Empty))a.ElectionId=db.ElectionId;
            return;
        }
        if(!exists)
        {
            if (db.ElectionSeriesId == Guid.Empty) db.ElectionSeriesId = db.ElectionId;
            using(var q=new SqlCommand("INSERT dbo.Elections(ElectionId,ElectionType,Term,StartDate,EndDate,StartTime,EndTime,IsOpen,IsCurrent,ElectionSeriesId,ElectionTrack,VoterAudience) VALUES(@id,@type,@term,@start,@end,@startTime,@endTime,@open,1,@series,@track,@audience)",c,t))
            {q.Parameters.AddWithValue("@id",db.ElectionId);q.Parameters.AddWithValue("@type",db.Election.Type);q.Parameters.AddWithValue("@term",db.Election.Term);AddElectionSchedule(q,db.Election);q.Parameters.AddWithValue("@open",db.Open);q.Parameters.AddWithValue("@series",db.ElectionSeriesId);q.Parameters.AddWithValue("@track",db.ElectionTrack);q.Parameters.AddWithValue("@audience",db.Election.VoterAudience);q.ExecuteNonQuery();}
            return;
        }
        UpdateElection(c,t,db);
    }

    private static void UpdateElection(SqlConnection c,SqlTransaction t,Db db)
    {
        using var q=new SqlCommand(@"UPDATE dbo.Elections SET ElectionType=@type,Term=@term,StartDate=@start,EndDate=@end,StartTime=@startTime,EndTime=@endTime,
            IsOpen=@open,VoterAudience=@audience,HasOpened=CASE WHEN @open=1 THEN 1 ELSE HasOpened END WHERE ElectionId=@id",c,t);
        q.Parameters.AddWithValue("@type",db.Election.Type);q.Parameters.AddWithValue("@term",db.Election.Term);
        AddElectionSchedule(q,db.Election);
        q.Parameters.Add("@audience",SqlDbType.NVarChar,12).Value=db.Election.VoterAudience;
        q.Parameters.AddWithValue("@open",db.Open);q.Parameters.AddWithValue("@id",db.ElectionId);q.ExecuteNonQuery();
    }

    private static void MigrateLegacyVotes(SqlConnection c, SqlTransaction t, Db db)
    {
        foreach(var group in db.Votes.GroupBy(v=>v.Voter))
        {
            var ballot=Guid.NewGuid();
            using(var q=new SqlCommand("INSERT dbo.Ballots(BallotId,ElectionId) VALUES(@b,@e)",c,t))
            { q.Parameters.AddWithValue("@b",ballot); q.Parameters.AddWithValue("@e",db.ElectionId); q.ExecuteNonQuery(); }
            foreach(var v in group)
            {
                using var q=new SqlCommand("INSERT dbo.BallotSelections(BallotId,ElectionId,PositionId,CandidateId) VALUES(@b,@e,@p,@c)",c,t);
                q.Parameters.AddWithValue("@b",ballot); q.Parameters.AddWithValue("@e",db.ElectionId); q.Parameters.AddWithValue("@p",v.Pos);
                q.Parameters.Add("@c",SqlDbType.NVarChar,50).Value=string.IsNullOrEmpty(v.Cand)?DBNull.Value:v.Cand; q.ExecuteNonQuery();
            }
            var voter=db.Voters.FirstOrDefault(v=>v.Id==group.Key);
            if(voter!=null)
            {
                voter.Voted=true;
                using var q=new SqlCommand("IF NOT EXISTS(SELECT 1 FROM dbo.VoterParticipation WHERE ElectionId=@e AND StudentId=@s) INSERT dbo.VoterParticipation(ElectionId,StudentId) VALUES(@e,@s)",c,t);
                q.Parameters.AddWithValue("@e",db.ElectionId); q.Parameters.AddWithValue("@s",voter.Id); q.ExecuteNonQuery();
            }
        }
        db.Votes.Clear();
    }

    private static void SanitizeArchivedSnapshots(Db db)
    {
        foreach(var archive in db.Archive)
        {
            var snapshot=archive.Snapshot;
            if(snapshot==null) continue;
            Parallel.ForEach(snapshot.Voters.Where(v=>!string.IsNullOrEmpty(v.Pin)),v=>
            {
                CreatePasswordHash(v.Pin,out var salt,out var hash);
                v.PinSalt=salt;v.PinHash=hash;v.Pin="";
            });
            foreach(var group in snapshot.Votes.Where(v=>!string.IsNullOrWhiteSpace(v.Voter)).GroupBy(v=>v.Voter))
            {
                var ballotId=Guid.NewGuid();
                foreach(var vote in group) { vote.BallotId=ballotId; vote.Voter=""; }
            }
            foreach(var group in snapshot.Votes.Where(v=>string.IsNullOrWhiteSpace(v.Voter)).GroupBy(v=>v.BallotId))
            {
                var ballotId=group.Key==Guid.Empty?Guid.NewGuid():group.Key;
                foreach(var vote in group) { vote.BallotId=ballotId; vote.Voter=""; }
            }
        }
    }

    private static void RemoveLegacyJson()
    {
        if (File.Exists(AppPaths.DataFile)) File.Delete(AppPaths.DataFile);
    }

    private static void AddElectionSchedule(SqlCommand command,ElectionInfo election)
    {
        command.Parameters.Add("@start",SqlDbType.Date).Value=DateOrNull(election.Start);
        command.Parameters.Add("@end",SqlDbType.Date).Value=DateOrNull(election.End);
        command.Parameters.Add("@startTime",SqlDbType.Time).Value=TimeOrNull(election.StartTime);
        command.Parameters.Add("@endTime",SqlDbType.Time).Value=TimeOrNull(election.EndTime);
    }

    private static object DateOrNull(string text) => DateTime.TryParseExact(text,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var date) ? date.Date : DBNull.Value;
    private static object TimeOrNull(string text) => TimeOnly.TryParseExact(text,"HH:mm",CultureInfo.InvariantCulture,DateTimeStyles.None,out var time) ? time.ToTimeSpan() : DBNull.Value;
    private static string DateText(SqlDataReader reader,int index) => reader.IsDBNull(index)?"":reader.GetDateTime(index).ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
    private static string TimeText(SqlDataReader reader,int index) => reader.IsDBNull(index)?"":TimeOnly.FromTimeSpan(reader.GetTimeSpan(index)).ToString("HH:mm",CultureInfo.InvariantCulture);
}
