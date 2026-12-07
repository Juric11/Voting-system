/* Run with SQL Server Management Studio or sqlcmd as a database administrator. */
IF DB_ID(N'STICollegeElectionDB') IS NULL
    CREATE DATABASE STICollegeElectionDB;
GO
USE STICollegeElectionDB;
GO

IF OBJECT_ID(N'dbo.Elections', N'U') IS NULL
CREATE TABLE dbo.Elections
(
    ElectionId uniqueidentifier NOT NULL CONSTRAINT PK_Elections PRIMARY KEY,
    ElectionType nvarchar(100) NOT NULL,
    Term nvarchar(30) NOT NULL,
    StartDate date NULL,
    EndDate date NULL,
    IsOpen bit NOT NULL CONSTRAINT DF_Elections_IsOpen DEFAULT(0),
    IsCurrent bit NOT NULL CONSTRAINT DF_Elections_IsCurrent DEFAULT(1),
    CreatedAt datetime2 NOT NULL CONSTRAINT DF_Elections_CreatedAt DEFAULT SYSUTCDATETIME(),
    CONSTRAINT UQ_Elections_TypeTerm UNIQUE(ElectionType, Term)
);
GO
IF COL_LENGTH(N'dbo.Elections',N'StartTime') IS NULL
    ALTER TABLE dbo.Elections ADD StartTime time(0) NULL;
IF COL_LENGTH(N'dbo.Elections',N'EndTime') IS NULL
    ALTER TABLE dbo.Elections ADD EndTime time(0) NULL;
GO
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;
GO
IF COL_LENGTH(N'dbo.Elections', N'VoterAudience') IS NULL
    ALTER TABLE dbo.Elections ADD VoterAudience nvarchar(12) NOT NULL
        CONSTRAINT DF_Elections_VoterAudience DEFAULT(N'ALL')
        CONSTRAINT CK_Elections_VoterAudience CHECK(VoterAudience IN
            (N'ALL',N'SCHOOL',N'JHS',N'SHS',N'COLLEGE',N'GRADE 7',N'GRADE 8',N'GRADE 9',N'GRADE 10',N'GRADE 11',N'GRADE 12'));
GO
IF OBJECT_DEFINITION(OBJECT_ID(N'dbo.CK_Elections_VoterAudience')) NOT LIKE N'%SHS_COLLEGE%'
BEGIN
    ALTER TABLE dbo.Elections DROP CONSTRAINT CK_Elections_VoterAudience;
    ALTER TABLE dbo.Elections WITH CHECK ADD CONSTRAINT CK_Elections_VoterAudience CHECK(VoterAudience IN
        (N'ALL',N'SCHOOL',N'JHS',N'SHS',N'COLLEGE',N'SHS_COLLEGE',N'GRADE 7',N'GRADE 8',N'GRADE 9',N'GRADE 10',N'GRADE 11',N'GRADE 12'));
END;
GO
IF OBJECT_DEFINITION(OBJECT_ID(N'dbo.CK_Elections_VoterAudience')) NOT LIKE N'%BSBA_BSAIS%'
BEGIN
    ALTER TABLE dbo.Elections DROP CONSTRAINT CK_Elections_VoterAudience;
    ALTER TABLE dbo.Elections WITH CHECK ADD CONSTRAINT CK_Elections_VoterAudience CHECK (
        VoterAudience IN (N'ALL',N'SCHOOL',N'JHS',N'SHS',N'COLLEGE',N'SHS_COLLEGE',N'BSBA_BSAIS',N'BSHM',N'BSIT',
            N'GRADE 7',N'GRADE 8',N'GRADE 9',N'GRADE 10',N'GRADE 11',N'GRADE 12')
        OR (LEFT(VoterAudience,6) IN (N'SHS11:',N'SHS12:')
            AND SUBSTRING(VoterAudience,7,12) IN (N'ABM',N'ASSH',N'BE',N'HUMSS',N'ICT',N'MAWD',N'STEM',N'GAS',N'TVL'))
        OR (LEFT(VoterAudience,4)=N'SHS:'
            AND SUBSTRING(VoterAudience,5,12) IN (N'ABM',N'ASSH',N'BE',N'HUMSS',N'ICT',N'MAWD',N'STEM',N'GAS',N'TVL'))
    );
END;
GO
/* Keep one current election per voting track. */
IF COL_LENGTH(N'dbo.Elections',N'ElectionTrack') IS NULL
BEGIN
    ALTER TABLE dbo.Elections ADD ElectionTrack nvarchar(8) NOT NULL
        CONSTRAINT DF_Elections_ElectionTrack DEFAULT(N'primary')
        CONSTRAINT CK_Elections_ElectionTrack CHECK(ElectionTrack IN (N'primary',N'college',N'school'));
    EXEC(N'UPDATE dbo.Elections SET ElectionTrack=CASE
        WHEN VoterAudience=N''COLLEGE'' THEN N''college''
        WHEN VoterAudience IN (N''SCHOOL'',N''JHS'',N''SHS'') THEN N''school''
        ELSE N''primary'' END;');
END;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'dbo.Elections') AND name=N'UX_Elections_TrackTypeTerm')
    EXEC(N'CREATE UNIQUE INDEX UX_Elections_TrackTypeTerm ON dbo.Elections(ElectionTrack,ElectionType,Term);');
DROP INDEX IF EXISTS UX_Elections_OneCurrent ON dbo.Elections;
ALTER TABLE dbo.Elections DROP CONSTRAINT IF EXISTS UQ_Elections_TypeTerm;
GO
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF COL_LENGTH(N'dbo.Elections',N'ElectionSeriesId') IS NULL
BEGIN
    ALTER TABLE dbo.Elections ADD ElectionSeriesId uniqueidentifier NULL;
    -- Before series were introduced, each track had a single sequence of elections.
    EXEC(N'WITH Series AS (
        SELECT ElectionId, FIRST_VALUE(ElectionId) OVER
            (PARTITION BY ElectionTrack ORDER BY CreatedAt, ElectionId) AS FirstElectionId
        FROM dbo.Elections
    ) UPDATE e SET ElectionSeriesId=s.FirstElectionId
      FROM dbo.Elections e JOIN Series s ON s.ElectionId=e.ElectionId;');
    ALTER TABLE dbo.Elections ALTER COLUMN ElectionSeriesId uniqueidentifier NOT NULL;
END;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'dbo.Elections') AND name=N'UX_Elections_CurrentSeries')
    EXEC(N'CREATE UNIQUE INDEX UX_Elections_CurrentSeries ON dbo.Elections(ElectionSeriesId) WHERE IsCurrent=1;');
DROP INDEX IF EXISTS UX_Elections_CurrentTrack ON dbo.Elections;
COMMIT TRANSACTION;
GO
IF COL_LENGTH(N'dbo.Elections',N'DivisionBallotLocked') IS NULL
    ALTER TABLE dbo.Elections ADD DivisionBallotLocked bit NOT NULL CONSTRAINT DF_Elections_DivisionBallotLocked DEFAULT(0);
GO
IF OBJECT_ID(N'dbo.Students', N'U') IS NULL
CREATE TABLE dbo.Students
(
    StudentId nvarchar(50) NOT NULL CONSTRAINT PK_Students PRIMARY KEY,
    LastName nvarchar(100) NOT NULL,
    FirstName nvarchar(100) NOT NULL,
    MiddleName nvarchar(100) NOT NULL CONSTRAINT DF_Students_Middle DEFAULT(N''),
    Suffix nvarchar(20) NOT NULL CONSTRAINT DF_Students_Suffix DEFAULT(N''),
    Section nvarchar(80) NOT NULL,
    PinSalt varbinary(32) NOT NULL,
    PinHash varbinary(64) NOT NULL,
    IsActive bit NOT NULL CONSTRAINT DF_Students_Active DEFAULT(1)
);
GO
IF COL_LENGTH(N'dbo.Students',N'GradeLevel') IS NULL
    ALTER TABLE dbo.Students ADD GradeLevel tinyint NULL CONSTRAINT CK_Students_GradeLevel CHECK(GradeLevel BETWEEN 7 AND 12);
IF COL_LENGTH(N'dbo.Students',N'ClassSection') IS NULL
    ALTER TABLE dbo.Students ADD ClassSection nvarchar(80) NULL;
IF COL_LENGTH(N'dbo.Students',N'ShsStrand') IS NULL
    ALTER TABLE dbo.Students ADD ShsStrand nvarchar(30) NULL;
IF COL_LENGTH(N'dbo.Students',N'VotingDivision') IS NULL
    ALTER TABLE dbo.Students ADD VotingDivision nvarchar(8) NULL
        CONSTRAINT CK_Students_VotingDivision CHECK(VotingDivision IN (N'JHS',N'SHS',N'COLLEGE'));
GO
IF OBJECT_ID(N'dbo.Administrators', N'U') IS NULL
CREATE TABLE dbo.Administrators
(
    AdministratorId nvarchar(50) NOT NULL CONSTRAINT PK_Administrators PRIMARY KEY,
    DisplayName nvarchar(150) NOT NULL,
    PasswordSalt varbinary(32) NOT NULL,
    PasswordHash varbinary(64) NOT NULL,
    IsActive bit NOT NULL CONSTRAINT DF_Administrators_Active DEFAULT(1),
    CreatedAt datetime2 NOT NULL CONSTRAINT DF_Administrators_CreatedAt DEFAULT SYSUTCDATETIME()
);
GO
IF OBJECT_ID(N'dbo.Positions', N'U') IS NULL
CREATE TABLE dbo.Positions
(
    PositionId nvarchar(50) NOT NULL CONSTRAINT PK_Positions PRIMARY KEY,
    ElectionId uniqueidentifier NOT NULL,
    Title nvarchar(150) NOT NULL,
    Description nvarchar(500) NOT NULL CONSTRAINT DF_Positions_Description DEFAULT(N''),
    Program nvarchar(30) NOT NULL CONSTRAINT DF_Positions_Program DEFAULT(N''),
    CONSTRAINT FK_Positions_Elections FOREIGN KEY(ElectionId) REFERENCES dbo.Elections(ElectionId),
    CONSTRAINT UQ_Positions_Election_Position UNIQUE(ElectionId, PositionId),
    CONSTRAINT UQ_Positions_Election_Title UNIQUE(ElectionId, Title)
);
GO
IF COL_LENGTH(N'dbo.Positions',N'MaxSelections') IS NULL
    ALTER TABLE dbo.Positions ADD MaxSelections tinyint NULL
        CONSTRAINT CK_Positions_MaxSelections CHECK(MaxSelections BETWEEN 1 AND 20);
IF COL_LENGTH(N'dbo.Positions',N'YearLevel') IS NULL
    ALTER TABLE dbo.Positions ADD YearLevel tinyint NULL
        CONSTRAINT CK_Positions_YearLevel CHECK(YearLevel BETWEEN 1 AND 4 OR YearLevel BETWEEN 7 AND 12);
IF COL_LENGTH(N'dbo.Positions',N'ShowInWorkspace') IS NULL
    ALTER TABLE dbo.Positions ADD ShowInWorkspace bit NOT NULL CONSTRAINT DF_Positions_ShowInWorkspace DEFAULT(0);
GO
IF OBJECT_ID(N'dbo.Candidates', N'U') IS NULL
CREATE TABLE dbo.Candidates
(
    CandidateId nvarchar(50) NOT NULL CONSTRAINT PK_Candidates PRIMARY KEY,
    ElectionId uniqueidentifier NOT NULL,
    PositionId nvarchar(50) NOT NULL,
    FullName nvarchar(200) NOT NULL,
    PhotoPath nvarchar(500) NOT NULL CONSTRAINT DF_Candidates_PhotoPath DEFAULT(N''),
    AvatarColor int NOT NULL CONSTRAINT DF_Candidates_AvatarColor DEFAULT(0),
    CONSTRAINT FK_Candidates_Position FOREIGN KEY(ElectionId, PositionId)
        REFERENCES dbo.Positions(ElectionId, PositionId),
    CONSTRAINT UQ_Candidates_Election_Candidate UNIQUE(ElectionId, CandidateId),
    CONSTRAINT UQ_Candidates_Election_Position_Candidate UNIQUE(ElectionId, PositionId, CandidateId)
);
GO
IF COL_LENGTH(N'dbo.Candidates', N'GroupDescription') IS NULL
    ALTER TABLE dbo.Candidates ADD GroupDescription nvarchar(200) NOT NULL
        CONSTRAINT DF_Candidates_GroupDescription DEFAULT(N'');
GO
IF OBJECT_ID(N'dbo.ElectionParties', N'U') IS NULL
CREATE TABLE dbo.ElectionParties
(
    ElectionId uniqueidentifier NOT NULL,
    Name nvarchar(100) NOT NULL,
    CONSTRAINT PK_ElectionParties PRIMARY KEY(ElectionId, Name),
    CONSTRAINT FK_ElectionParties_Elections FOREIGN KEY(ElectionId) REFERENCES dbo.Elections(ElectionId) ON DELETE CASCADE
);
GO
IF OBJECT_ID(N'dbo.VoterParticipation', N'U') IS NULL
CREATE TABLE dbo.VoterParticipation
(
    ElectionId uniqueidentifier NOT NULL,
    StudentId nvarchar(50) NOT NULL,
    CONSTRAINT PK_VoterParticipation PRIMARY KEY(ElectionId, StudentId),
    CONSTRAINT FK_Participation_Election FOREIGN KEY(ElectionId) REFERENCES dbo.Elections(ElectionId),
    CONSTRAINT FK_Participation_Student FOREIGN KEY(StudentId) REFERENCES dbo.Students(StudentId)
);
GO
/* Participation is a yes/no eligibility record. A timestamp could correlate a voter to a ballot. */
IF COL_LENGTH(N'dbo.VoterParticipation',N'ParticipatedAt') IS NOT NULL
BEGIN
    IF OBJECT_ID(N'dbo.DF_Participation_Time',N'D') IS NOT NULL
        ALTER TABLE dbo.VoterParticipation DROP CONSTRAINT DF_Participation_Time;
    ALTER TABLE dbo.VoterParticipation DROP COLUMN ParticipatedAt;
END;
GO
IF OBJECT_ID(N'dbo.Ballots', N'U') IS NULL
CREATE TABLE dbo.Ballots
(
    BallotId uniqueidentifier NOT NULL CONSTRAINT PK_Ballots PRIMARY KEY,
    ElectionId uniqueidentifier NOT NULL,
    SubmittedAt datetime2 NOT NULL CONSTRAINT DF_Ballots_SubmittedAt DEFAULT SYSUTCDATETIME(),
    CONSTRAINT FK_Ballots_Election FOREIGN KEY(ElectionId) REFERENCES dbo.Elections(ElectionId),
    CONSTRAINT UQ_Ballots_Election_Ballot UNIQUE(ElectionId, BallotId)
);
GO
IF OBJECT_ID(N'dbo.BallotSelections', N'U') IS NULL
CREATE TABLE dbo.BallotSelections
(
    SelectionId bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_BallotSelections PRIMARY KEY,
    BallotId uniqueidentifier NOT NULL,
    ElectionId uniqueidentifier NOT NULL,
    PositionId nvarchar(50) NOT NULL,
    CandidateId nvarchar(50) NULL,
    CONSTRAINT FK_Selections_Ballot FOREIGN KEY(ElectionId, BallotId)
        REFERENCES dbo.Ballots(ElectionId, BallotId),
    CONSTRAINT FK_Selections_Position FOREIGN KEY(ElectionId, PositionId)
        REFERENCES dbo.Positions(ElectionId, PositionId),
    CONSTRAINT FK_Selections_Candidate FOREIGN KEY(ElectionId, PositionId, CandidateId)
        REFERENCES dbo.Candidates(ElectionId, PositionId, CandidateId)
);
GO
IF COL_LENGTH(N'dbo.BallotSelections',N'SelectionId') IS NULL
    ALTER TABLE dbo.BallotSelections ADD SelectionId bigint IDENTITY(1,1) NOT NULL;
GO
IF EXISTS
(
    SELECT 1 FROM sys.key_constraints kc
    JOIN sys.index_columns ic ON ic.object_id=kc.parent_object_id AND ic.index_id=kc.unique_index_id AND ic.key_ordinal=1
    JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
    WHERE kc.parent_object_id=OBJECT_ID(N'dbo.BallotSelections') AND kc.name=N'PK_BallotSelections'
      AND c.name<>N'SelectionId'
)
BEGIN
    ALTER TABLE dbo.BallotSelections DROP CONSTRAINT PK_BallotSelections;
    ALTER TABLE dbo.BallotSelections ADD CONSTRAINT PK_BallotSelections PRIMARY KEY(SelectionId);
END;
GO
IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'dbo.BallotSelections') AND name=N'UX_BallotSelections_Choice')
    DROP INDEX UX_BallotSelections_Choice ON dbo.BallotSelections;
GO
IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'dbo.BallotSelections') AND name=N'UX_BallotSelections_Abstain')
    DROP INDEX UX_BallotSelections_Abstain ON dbo.BallotSelections;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'dbo.BallotSelections') AND name=N'UX_BallotSelections_UniqueSelection')
    CREATE UNIQUE INDEX UX_BallotSelections_UniqueSelection ON dbo.BallotSelections(BallotId,PositionId,CandidateId);
GO
IF OBJECT_ID(N'dbo.ElectionVotingCodes', N'U') IS NULL
CREATE TABLE dbo.ElectionVotingCodes
(
    ElectionId uniqueidentifier NOT NULL,
    StudentId nvarchar(50) NOT NULL,
    VotingCode char(4) COLLATE Latin1_General_100_BIN2 NOT NULL,
    CONSTRAINT PK_ElectionVotingCodes PRIMARY KEY(ElectionId, StudentId),
    CONSTRAINT UQ_ElectionVotingCodes_Code UNIQUE(ElectionId, VotingCode),
    CONSTRAINT CK_ElectionVotingCodes_Digits CHECK(VotingCode LIKE '[0-9][0-9][0-9][0-9]'),
    CONSTRAINT FK_ElectionVotingCodes_Election FOREIGN KEY(ElectionId) REFERENCES dbo.Elections(ElectionId),
    CONSTRAINT FK_ElectionVotingCodes_Student FOREIGN KEY(StudentId) REFERENCES dbo.Students(StudentId)
);
GO
IF OBJECT_ID(N'dbo.ElectionAccessCodes',N'U') IS NULL
CREATE TABLE dbo.ElectionAccessCodes
(
    CodeId uniqueidentifier NOT NULL CONSTRAINT PK_ElectionAccessCodes PRIMARY KEY DEFAULT NEWID(),
    ElectionId uniqueidentifier NOT NULL REFERENCES dbo.Elections(ElectionId),
    StudentId nvarchar(50) NOT NULL REFERENCES dbo.Students(StudentId),
    Division nvarchar(8) NOT NULL CHECK(Division IN (N'JHS',N'SHS',N'COLLEGE')),
    CodeLookup binary(32) NOT NULL,
    ProtectedCode binary(34) NOT NULL,
    RevokedAt datetime2 NULL,
    UsedAt datetime2 NULL,
    CONSTRAINT UQ_ElectionAccessCodes_Lookup UNIQUE(ElectionId,CodeLookup)
);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'dbo.ElectionAccessCodes') AND name=N'UX_ElectionAccessCodes_Active')
    CREATE UNIQUE INDEX UX_ElectionAccessCodes_Active ON dbo.ElectionAccessCodes(ElectionId,StudentId) WHERE RevokedAt IS NULL;
GO

IF COL_LENGTH(N'dbo.Elections', N'HasOpened') IS NULL
BEGIN
    ALTER TABLE dbo.Elections ADD HasOpened bit NOT NULL CONSTRAINT DF_Elections_HasOpened DEFAULT(0);
    EXEC(N'UPDATE e SET HasOpened=1 FROM dbo.Elections e
        WHERE e.IsOpen=1 OR e.IsCurrent=0
        OR EXISTS (SELECT 1 FROM dbo.Ballots b WHERE b.ElectionId=e.ElectionId)
        OR EXISTS (SELECT 1 FROM dbo.VoterParticipation p WHERE p.ElectionId=e.ElectionId);');
END;
GO

IF OBJECT_ID(N'dbo.ElectionArchives', N'U') IS NULL
CREATE TABLE dbo.ElectionArchives
(
    ArchiveId nvarchar(50) NOT NULL CONSTRAINT PK_ElectionArchives PRIMARY KEY,
    ElectionId uniqueidentifier NOT NULL,
    ArchivedAt datetime2 NOT NULL CONSTRAINT DF_Archives_ArchivedAt DEFAULT SYSUTCDATETIME(),
    EligibleVoters int NOT NULL,
    ParticipatingVoters int NOT NULL,
    SnapshotJson nvarchar(max) NULL,
    CONSTRAINT FK_Archives_Election FOREIGN KEY(ElectionId) REFERENCES dbo.Elections(ElectionId)
);
GO
IF COL_LENGTH(N'dbo.ElectionArchives',N'PublishedAt') IS NULL
    ALTER TABLE dbo.ElectionArchives ADD PublishedAt datetime2 NULL;
GO
IF OBJECT_ID(N'dbo.AdminActivityLogs', N'U') IS NULL
CREATE TABLE dbo.AdminActivityLogs
(
    ActivityId bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_AdminActivityLogs PRIMARY KEY,
    AdministratorId nvarchar(50) NULL,
    Action nvarchar(100) NOT NULL,
    Details nvarchar(1000) NOT NULL CONSTRAINT DF_AdminActivity_Details DEFAULT(N''),
    OccurredAt datetime2 NOT NULL CONSTRAINT DF_AdminActivity_Time DEFAULT SYSUTCDATETIME(),
    CONSTRAINT FK_AdminActivity_Admin FOREIGN KEY(AdministratorId) REFERENCES dbo.Administrators(AdministratorId)
);
GO

/* Table-valued parameter used to submit a complete ballot atomically. */
IF OBJECT_ID(N'dbo.SubmitBallot',N'P') IS NOT NULL
    DROP PROCEDURE dbo.SubmitBallot;
GO
IF TYPE_ID(N'dbo.BallotSelectionInput') IS NOT NULL
    DROP TYPE dbo.BallotSelectionInput;
GO
CREATE TYPE dbo.BallotSelectionInput AS TABLE
(
    PositionId nvarchar(50) NOT NULL,
    CandidateId nvarchar(50) NULL
);
GO
IF TYPE_ID(N'dbo.StudentInput') IS NULL
    EXEC(N'CREATE TYPE dbo.StudentInput AS TABLE
          (StudentId nvarchar(50) NOT NULL PRIMARY KEY, LastName nvarchar(100) NOT NULL,
           FirstName nvarchar(100) NOT NULL, MiddleName nvarchar(100) NOT NULL, Suffix nvarchar(20) NOT NULL,
           Section nvarchar(80) NOT NULL, IsActive bit NOT NULL, PinSalt varbinary(32) NOT NULL,
           PinHash varbinary(64) NOT NULL)');
GO
IF TYPE_ID(N'dbo.StudentIdInput') IS NULL
    EXEC(N'CREATE TYPE dbo.StudentIdInput AS TABLE (StudentId nvarchar(50) NOT NULL PRIMARY KEY)');
GO

CREATE OR ALTER PROCEDURE dbo.GetStudentCredential @StudentId nvarchar(50)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT PinSalt,PinHash,IsActive FROM dbo.Students WHERE StudentId=@StudentId;
END;
GO
CREATE OR ALTER PROCEDURE dbo.GetAdministratorCredential @AdministratorId nvarchar(50)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT PasswordSalt,PasswordHash FROM dbo.Administrators
    WHERE AdministratorId=@AdministratorId AND IsActive=1;
END;
GO
CREATE OR ALTER PROCEDURE dbo.UpsertPosition
    @PositionId nvarchar(50),@ElectionId uniqueidentifier,@Title nvarchar(150),
    @Description nvarchar(500),@Program nvarchar(30),@MaxSelections tinyint=NULL,@YearLevel tinyint=NULL,@ShowInWorkspace bit=0
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS(SELECT 1 FROM dbo.Positions WHERE PositionId=@PositionId)
        UPDATE dbo.Positions SET Title=@Title,Description=@Description,Program=@Program,MaxSelections=@MaxSelections,YearLevel=@YearLevel,ShowInWorkspace=@ShowInWorkspace WHERE PositionId=@PositionId;
    ELSE INSERT dbo.Positions(PositionId,ElectionId,Title,Description,Program,MaxSelections,YearLevel,ShowInWorkspace)
        VALUES(@PositionId,@ElectionId,@Title,@Description,@Program,@MaxSelections,@YearLevel,@ShowInWorkspace);
END;
GO
CREATE OR ALTER PROCEDURE dbo.UpsertCandidate
    @CandidateId nvarchar(50),@ElectionId uniqueidentifier,@PositionId nvarchar(50),
    @FullName nvarchar(200),@AvatarColor int,@PhotoPath nvarchar(500),@GroupDescription nvarchar(200)=NULL
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS(SELECT 1 FROM dbo.Candidates WHERE CandidateId=@CandidateId)
        UPDATE dbo.Candidates SET PositionId=@PositionId,FullName=@FullName,
            AvatarColor=@AvatarColor,PhotoPath=@PhotoPath,GroupDescription=COALESCE(@GroupDescription,GroupDescription) WHERE CandidateId=@CandidateId;
    ELSE INSERT dbo.Candidates(CandidateId,ElectionId,PositionId,FullName,AvatarColor,PhotoPath,GroupDescription)
        VALUES(@CandidateId,@ElectionId,@PositionId,@FullName,@AvatarColor,@PhotoPath,COALESCE(@GroupDescription,N''));
END;
GO
CREATE OR ALTER PROCEDURE dbo.UpsertStudent
    @StudentId nvarchar(50),@LastName nvarchar(100),@FirstName nvarchar(100),
    @MiddleName nvarchar(100),@Suffix nvarchar(20),@Section nvarchar(80),
    @IsActive bit,@PinSalt varbinary(32),@PinHash varbinary(64)
AS
BEGIN
    SET NOCOUNT ON;
    IF EXISTS(SELECT 1 FROM dbo.Students WHERE StudentId=@StudentId)
        UPDATE dbo.Students SET LastName=@LastName,FirstName=@FirstName,MiddleName=@MiddleName,
            Suffix=@Suffix,Section=@Section,IsActive=@IsActive,PinSalt=@PinSalt,PinHash=@PinHash
            WHERE StudentId=@StudentId;
    ELSE INSERT dbo.Students(StudentId,LastName,FirstName,MiddleName,Suffix,Section,IsActive,PinSalt,PinHash)
        VALUES(@StudentId,@LastName,@FirstName,@MiddleName,@Suffix,@Section,@IsActive,@PinSalt,@PinHash);
END;
GO
CREATE OR ALTER PROCEDURE dbo.UpsertStudents @Students dbo.StudentInput READONLY
AS
BEGIN
    SET NOCOUNT ON;
    UPDATE target SET LastName=source.LastName,FirstName=source.FirstName,MiddleName=source.MiddleName,
        Suffix=source.Suffix,Section=source.Section,IsActive=source.IsActive,
        PinSalt=source.PinSalt,PinHash=source.PinHash
    FROM dbo.Students target JOIN @Students source ON source.StudentId=target.StudentId;
    INSERT dbo.Students(StudentId,LastName,FirstName,MiddleName,Suffix,Section,IsActive,PinSalt,PinHash)
    SELECT source.StudentId,source.LastName,source.FirstName,source.MiddleName,source.Suffix,source.Section,
        source.IsActive,source.PinSalt,source.PinHash
    FROM @Students source WHERE NOT EXISTS(SELECT 1 FROM dbo.Students target WITH (UPDLOCK,HOLDLOCK)
                                          WHERE target.StudentId=source.StudentId);
END;
GO
CREATE OR ALTER PROCEDURE dbo.SyncParticipation
    @ElectionId uniqueidentifier,@Participants dbo.StudentIdInput READONLY
AS
BEGIN
    SET NOCOUNT ON;
    /* Regular saves only add participation; only the explicit reset action removes it. */
    INSERT dbo.VoterParticipation(ElectionId,StudentId)
    SELECT @ElectionId,source.StudentId FROM @Participants source
    WHERE NOT EXISTS(SELECT 1 FROM dbo.VoterParticipation target WITH (UPDLOCK,HOLDLOCK)
                     WHERE target.ElectionId=@ElectionId AND target.StudentId=source.StudentId);
END;
GO

CREATE OR ALTER FUNCTION dbo.StudentVotingGroup(@Section nvarchar(80))
RETURNS TABLE
AS
RETURN
(
    SELECT code.ProgramCode, school.GradeLevel, tertiary.YearLevel AS CollegeYearLevel,
        CASE
            WHEN code.ProgramCode = N'COLLEGE' OR code.ProgramCode LIKE N'BS[A-Z][A-Z]%' THEN N'COLLEGE'
            WHEN school.GradeLevel BETWEEN 7 AND 10 THEN N'JHS'
            WHEN school.GradeLevel BETWEEN 11 AND 12 THEN N'SHS'
            WHEN code.ProgramCode = N'JHS' OR section.Label = N'JUNIOR HIGH SCHOOL' THEN N'JHS'
            WHEN code.ProgramCode IN (N'SHS', N'ABM', N'ASSH', N'BE', N'HUMSS', N'ICT', N'MAWD', N'STEM', N'GAS', N'TVL')
                 OR section.Label = N'SENIOR HIGH SCHOOL' THEN N'SHS'
        END AS Cohort
    FROM (VALUES (UPPER(LTRIM(RTRIM(REPLACE(REPLACE(@Section,NCHAR(9),N' '),N'-',N' ')))))) section(Label)
    CROSS APPLY (VALUES (LEFT(section.Label, CHARINDEX(N' ',section.Label+N' ')-1))) raw(ProgramCode)
    CROSS APPLY (VALUES (CASE WHEN raw.ProgramCode=N'ITMAWD' THEN N'MAWD' ELSE raw.ProgramCode END)) code(ProgramCode)
    OUTER APPLY
    (
        SELECT MIN(TRY_CONVERT(int, token.value)) AS GradeLevel
        FROM STRING_SPLIT(section.Label, N' ') token
        WHERE token.value IN (N'7',N'8',N'9',N'10',N'11',N'12')
        HAVING COUNT(DISTINCT token.value)=1
    ) school
    OUTER APPLY
    (
        SELECT MIN(TRY_CONVERT(int,LEFT(token.value,1))) AS YearLevel
        FROM STRING_SPLIT(section.Label,N' ') token
        WHERE token.value LIKE N'[1-4]' OR token.value LIKE N'[1-4][A-Z]'
           OR token.value LIKE N'[1-4]Y[0-9]%' OR token.value IN (N'1ST',N'2ND',N'3RD',N'4TH')
        HAVING COUNT(DISTINCT LEFT(token.value,1))=1
    ) tertiary
);
GO

CREATE OR ALTER TRIGGER dbo.SyncStudentVotingDivision ON dbo.Students AFTER INSERT, UPDATE AS
BEGIN
    IF ROWCOUNT_BIG()=0 RETURN;
    SET NOCOUNT ON;
    UPDATE s SET VotingDivision=g.Cohort
    FROM dbo.Students s JOIN inserted i ON i.StudentId=s.StudentId
    CROSS APPLY dbo.StudentVotingGroup(s.Section) g
    WHERE ISNULL(s.VotingDivision,N'')<>ISNULL(g.Cohort,N'');
END;
GO
UPDATE s SET VotingDivision=g.Cohort
FROM dbo.Students s CROSS APPLY dbo.StudentVotingGroup(s.Section) g
WHERE ISNULL(s.VotingDivision,N'')<>ISNULL(g.Cohort,N'');
GO

CREATE OR ALTER FUNCTION dbo.EligiblePositionVoter
(
    @Audience nvarchar(20),
    @Program nvarchar(30),
    @YearLevel tinyint,
    @Section nvarchar(80)
)
RETURNS TABLE
AS
RETURN
(
    SELECT 1 AS Eligible
    FROM dbo.StudentVotingGroup(@Section) student
    CROSS APPLY (VALUES (UPPER(LTRIM(RTRIM(@Program))))) scope(Program)
    WHERE (@YearLevel IS NULL OR @YearLevel=CASE WHEN student.Cohort=N'COLLEGE' THEN student.CollegeYearLevel ELSE student.GradeLevel END)
      AND (@Audience IN (N'ALL', student.Cohort)
           OR (@Audience=N'SCHOOL' AND student.Cohort IN (N'JHS',N'SHS'))
           OR (@Audience=N'SHS_COLLEGE' AND student.Cohort IN (N'SHS',N'COLLEGE'))
           OR (student.Cohort=N'COLLEGE' AND
               ((@Audience=N'BSBA_BSAIS' AND student.ProgramCode IN (N'BSBA',N'BSBAOM',N'BSAIS'))
               OR (@Audience IN (N'BSHM',N'BSIT') AND @Audience=student.ProgramCode)))
           OR (student.Cohort=N'SHS' AND student.GradeLevel IN (11,12)
               AND @Audience IN (CONCAT(N'SHS:',student.ProgramCode),CONCAT(N'SHS',student.GradeLevel,N':',student.ProgramCode)))
           OR (student.Cohort IN (N'JHS',N'SHS') AND @Audience=CONCAT(N'GRADE ',student.GradeLevel)))
      AND
      (
          (scope.Program=N'ALL' AND @Audience=N'ALL' AND student.Cohort IN (N'JHS',N'SHS',N'COLLEGE'))
          OR (student.Cohort IN (N'JHS', N'SHS') AND
              (scope.Program=student.Cohort OR (scope.Program=N'SCHOOL' AND @Audience<>N'SHS_COLLEGE')
               OR scope.Program = CONCAT(N'GRADE ', student.GradeLevel)))
          OR (student.Cohort=N'SHS' AND scope.Program IN (N'ABM',N'ASSH',N'BE',N'HUMSS',N'ICT',N'MAWD',N'STEM',N'GAS',N'TVL')
              AND scope.Program=student.ProgramCode)
          OR (student.Cohort=N'COLLEGE' AND
              (scope.Program IN (N'',N'COLLEGE',student.ProgramCode)
               OR (scope.Program=N'BSBA' AND student.ProgramCode=N'BSBAOM')))
      )
);
GO

CREATE OR ALTER FUNCTION dbo.EligibleBallotPositions
(
    @ElectionId uniqueidentifier,
    @Section nvarchar(80)
)
RETURNS TABLE
AS
RETURN
(
    SELECT p.PositionId, p.Title
    FROM dbo.Positions p
    JOIN dbo.Elections e ON e.ElectionId=p.ElectionId
    CROSS APPLY dbo.EligiblePositionVoter(e.VoterAudience,p.Program,p.YearLevel,@Section) voter
    WHERE p.ElectionId=@ElectionId
);
GO

/* Align draft representative voting groups with their named programs. */
UPDATE p SET Program=representative.Program
FROM dbo.Positions p
JOIN dbo.Elections e ON e.ElectionId=p.ElectionId
CROSS APPLY (VALUES
    (N'BSAIS',N'Bachelor of Science in Accounting Information System Representative'),
    (N'BSBA',N'Bachelor of Science in Business Administration Representative'),
    (N'BSBAOM',N'BSBAOM Representative'),
    (N'BSCPE',N'Bachelor of Science in Computer Engineering Representative'),
    (N'BSIT',N'Bachelor of Science in Information Technology Representative'),
    (N'BSHM',N'Bachelor of Science in Hospitality Management Representative'),
    (N'BSTM',N'Bachelor of Science in Tourism Management Representative')
) representative(Program,Title)
WHERE e.IsCurrent=1 AND e.IsOpen=0 AND e.HasOpened=0 AND e.ElectionTrack IN (N'college',N'primary')
  AND (p.Title=representative.Title OR p.Title=CONCAT(representative.Program,N' Representative'))
  AND p.Program<>representative.Program;
GO

/* Align existing draft grade representatives with their named grades. */
UPDATE p SET Program=CONCAT(N'GRADE ',grade.Level),YearLevel=grade.Level
FROM dbo.Positions p
JOIN dbo.Elections e ON e.ElectionId=p.ElectionId
CROSS JOIN (VALUES (7),(8),(9),(10),(11),(12)) grade(Level)
WHERE e.IsCurrent=1 AND e.IsOpen=0 AND e.HasOpened=0 AND e.ElectionTrack IN (N'school',N'primary')
  AND REPLACE(LTRIM(RTRIM(p.Title)),N' ',N'') IN
      (CONCAT(N'Grade',grade.Level,N'Representative'),CONCAT(N'Gr',grade.Level,N'Representative'),
       CONCAT(N'Gr.',grade.Level,N'Representative'))
  AND (p.Program<>CONCAT(N'GRADE ',grade.Level) OR p.YearLevel<>grade.Level);
GO

/* Track the one-time batch independently of historical codes for a different electorate. */
IF COL_LENGTH(N'dbo.Elections', N'VotingCodesGeneratedAt') IS NULL
BEGIN
    ALTER TABLE dbo.Elections ADD VotingCodesGeneratedAt datetime2 NULL;
    EXEC(N'UPDATE e SET VotingCodesGeneratedAt=SYSUTCDATETIME()
        FROM dbo.Elections e
        WHERE EXISTS (SELECT 1 FROM dbo.ElectionAccessCodes c
            JOIN dbo.Students s ON s.StudentId=c.StudentId AND s.VotingDivision=c.Division
            WHERE c.ElectionId=e.ElectionId
              AND EXISTS (SELECT 1 FROM dbo.EligibleBallotPositions(e.ElectionId,s.Section)));');
END;
GO

/* Add a default SHS office only to a closed, unused current ballot. */
INSERT dbo.Positions (PositionId, ElectionId, Title, Description, Program)
SELECT CONCAT(N'POS-', NEWID()), e.ElectionId, N'SHS Representative',
       N'Represents senior high school students.', N'SHS'
FROM dbo.Elections e
WHERE e.IsCurrent = 1 AND e.IsOpen = 0
  AND NOT EXISTS (SELECT 1 FROM dbo.Ballots b WHERE b.ElectionId = e.ElectionId)
  AND NOT EXISTS (SELECT 1 FROM dbo.Positions p WHERE p.ElectionId = e.ElectionId
                  AND (p.Title = N'SHS Representative'
                       OR UPPER(LTRIM(RTRIM(p.Program))) IN (N'SHS', N'ABM', N'ASSH', N'BE', N'HUMSS', N'ICT', N'MAWD', N'STEM', N'GAS', N'TVL')));
GO

/* Keep existing ballots intact when adding a default JHS office. */
INSERT dbo.Positions (PositionId, ElectionId, Title, Description, Program)
SELECT CONCAT(N'POS-', NEWID()), e.ElectionId, N'JHS Representative',
       N'Represents junior high school students.', N'JHS'
FROM dbo.Elections e
WHERE e.IsCurrent = 1 AND e.IsOpen = 0
  AND NOT EXISTS (SELECT 1 FROM dbo.Ballots b WHERE b.ElectionId=e.ElectionId)
  AND NOT EXISTS (SELECT 1 FROM dbo.VoterParticipation v WHERE v.ElectionId=e.ElectionId)
  AND NOT EXISTS (SELECT 1 FROM dbo.Positions p WHERE p.ElectionId=e.ElectionId
      AND (p.Title=N'JHS Representative' OR UPPER(LTRIM(RTRIM(p.Program)))=N'JHS'));
GO

CREATE OR ALTER FUNCTION dbo.WithinVotingWindow
(
    @StartDate date, @StartTime time(0), @EndDate date, @EndTime time(0), @Now datetime2(7)
)
RETURNS TABLE
AS
RETURN
(
    SELECT 1 AS IsWithinWindow
    FROM (VALUES (CONVERT(date,@Now),CONVERT(time(7),@Now))) clock(Today,TimeOfDay)
    WHERE (@StartDate IS NULL OR @StartDate<clock.Today OR
         (@StartDate=clock.Today AND (@StartTime IS NULL OR @StartTime<=clock.TimeOfDay)))
      AND (@EndDate IS NULL OR @EndDate>clock.Today OR
         (@EndDate=clock.Today AND (@EndTime IS NULL OR @EndTime>clock.TimeOfDay)))
);
GO

CREATE OR ALTER PROCEDURE dbo.SubmitBallot
    @ElectionId uniqueidentifier,
    @StudentId nvarchar(50),
    @BallotId uniqueidentifier,
    @Selections dbo.BallotSelectionInput READONLY,
    @CodeId uniqueidentifier
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    BEGIN TRY
    BEGIN TRANSACTION;
    IF NOT EXISTS (SELECT 1 FROM dbo.Elections e WITH (UPDLOCK, HOLDLOCK)
                   CROSS APPLY dbo.WithinVotingWindow(e.StartDate,e.StartTime,e.EndDate,e.EndTime,
                       DATEADD(hour,8,SYSUTCDATETIME())) windowStatus
                   WHERE e.ElectionId=@ElectionId AND e.IsCurrent=1 AND e.IsOpen=1)
        THROW 51001, 'Voting is closed.', 1;
    IF NOT EXISTS (SELECT 1 FROM dbo.Students WHERE StudentId=@StudentId AND IsActive=1)
        THROW 51002, 'Voter is not eligible.', 1;
    IF EXISTS (SELECT 1 FROM dbo.ElectionAccessCodes WHERE ElectionId=@ElectionId AND StudentId=@StudentId
               AND CodeId=@CodeId AND RevokedAt IS NULL AND UsedAt IS NOT NULL)
        THROW 51003, 'This ballot was already received.', 1;
    IF NOT EXISTS (SELECT 1 FROM dbo.ElectionAccessCodes vc JOIN dbo.Students s ON s.StudentId=vc.StudentId
                   WHERE vc.ElectionId=@ElectionId AND vc.StudentId=@StudentId AND vc.CodeId=@CodeId
                     AND vc.Division=s.VotingDivision AND vc.RevokedAt IS NULL AND vc.UsedAt IS NULL)
        THROW 51002, 'Re-enter your current voting code.', 1;
    DECLARE @StudentSection nvarchar(80);
    SELECT @StudentSection=Section FROM dbo.Students WHERE StudentId=@StudentId;
    DECLARE @EligiblePositions TABLE (PositionId nvarchar(50) PRIMARY KEY);
    INSERT @EligiblePositions (PositionId)
        SELECT PositionId FROM dbo.EligibleBallotPositions(@ElectionId, @StudentSection);
    IF NOT EXISTS (SELECT 1 FROM @EligiblePositions)
        THROW 51006, 'No ballot positions are available for this voter''s section.', 1;
    IF EXISTS (SELECT 1 FROM @Selections s LEFT JOIN @EligiblePositions p ON p.PositionId=s.PositionId
               WHERE p.PositionId IS NULL)
        THROW 51006, 'The ballot includes a position outside the voter''s voting group or program.', 1;
    IF EXISTS (SELECT 1 FROM dbo.VoterParticipation WHERE ElectionId=@ElectionId AND StudentId=@StudentId)
        THROW 51003, 'This voter has already voted.', 1;
    IF EXISTS
    (
        SELECT 1 FROM @Selections s
        LEFT JOIN dbo.Positions p ON p.ElectionId=@ElectionId AND p.PositionId=s.PositionId
        LEFT JOIN dbo.Candidates c ON c.ElectionId=@ElectionId AND c.PositionId=s.PositionId
                                  AND c.CandidateId=s.CandidateId
        WHERE p.PositionId IS NULL OR (s.CandidateId IS NOT NULL AND c.CandidateId IS NULL)
    ) THROW 51004, 'The ballot contains an invalid selection.', 1;
    IF EXISTS
    (
        SELECT s.PositionId,s.CandidateId FROM @Selections s
        GROUP BY s.PositionId,s.CandidateId HAVING COUNT(*)>1
    ) THROW 51007, 'A candidate was selected more than once.', 1;
    IF EXISTS
    (
        SELECT s.PositionId FROM @Selections s
        GROUP BY s.PositionId
        HAVING SUM(CASE WHEN s.CandidateId IS NULL THEN 1 ELSE 0 END)>0 AND COUNT(*)>1
    ) THROW 51008, 'Abstention cannot be combined with candidate selections.', 1;
    IF EXISTS
    (
        SELECT p.PositionId
        FROM @Selections s
        JOIN dbo.Positions p ON p.ElectionId=@ElectionId AND p.PositionId=s.PositionId
        GROUP BY p.PositionId,p.Title,p.MaxSelections
        HAVING COUNT(s.CandidateId)>
            COALESCE(p.MaxSelections, CASE WHEN p.Title IN (N'Business Manager',N'Peace Officer') THEN 2
                 WHEN p.Title=N'Creative Team Member' THEN 4
                 ELSE 1 END)
    ) THROW 51009, 'Too many candidates were selected for a position.', 1;
    IF EXISTS
    (
        SELECT 1 FROM @EligiblePositions p
        LEFT JOIN @Selections s ON s.PositionId=p.PositionId
        WHERE s.PositionId IS NULL
    )
        THROW 51005, 'The ballot is incomplete.', 1;
    INSERT dbo.VoterParticipation(ElectionId,StudentId) VALUES(@ElectionId,@StudentId);
    INSERT dbo.Ballots(BallotId,ElectionId) VALUES(@BallotId,@ElectionId);
    INSERT dbo.BallotSelections(BallotId,ElectionId,PositionId,CandidateId)
        SELECT @BallotId,@ElectionId,PositionId,CandidateId FROM @Selections;
    UPDATE dbo.ElectionAccessCodes SET UsedAt=SYSUTCDATETIME() WHERE CodeId=@CodeId;
    COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        /* Always release the transaction so a rejected ballot never leaves the session in a doomed state. */
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END;
GO

CREATE OR ALTER PROCEDURE dbo.GetElectionResults @ElectionId uniqueidentifier
AS
BEGIN
    SET NOCOUNT ON;
    SELECT p.PositionId,p.Title,p.Program,c.CandidateId,c.FullName,COUNT(bs.CandidateId) AS VoteCount
    FROM dbo.Positions p
    LEFT JOIN dbo.Candidates c ON c.ElectionId=p.ElectionId AND c.PositionId=p.PositionId
    LEFT JOIN dbo.BallotSelections bs ON bs.ElectionId=p.ElectionId AND bs.PositionId=p.PositionId
                                      AND bs.CandidateId=c.CandidateId
    WHERE p.ElectionId=@ElectionId
    GROUP BY p.PositionId,p.Title,p.Program,c.CandidateId,c.FullName
    ORDER BY p.PositionId,VoteCount DESC,c.FullName;
END;
GO
