# SQL Server setup

1. Install SQL Server or SQL Server LocalDB and make sure the instance is running.
2. Open `Schema.sql` in SQL Server Management Studio and execute it. The script creates `STICollegeElectionDB`, its tables, constraints, and stored procedures. Re-run it after schema changes; its ballot-selection migration preserves existing selections while enabling multi-candidate positions. Run it using a Windows account that can create databases and tables.
3. Edit `appsettings.json` beside the project file and change its `Server` value to your SQL Server instance. The current file uses SQL Express with Windows authentication; `appsettings.json.example` shows a LocalDB alternative. You can also set `STIELECTION_SQL_CONNECTION_STRING` in the environment.
4. Run `dotnet run -- --check-database` to verify database read/write access and initialize an empty database. It returns a nonzero exit code on failure. Or run `dotnet run` to open the existing WinForms UI. On an empty database, the app creates the initial election and positions. If `voters.tsv` is present, its voter entries are imported and PINs are hashed before SQL storage. No sample candidates or administrator passwords are created.
5. Open **Admin Login** on first run and enter the administrator ID and a password of at least 12 characters. That creates the first administrator account with a salted PBKDF2 hash.

The app uses ADO.NET through `Microsoft.Data.SqlClient`. Do not commit a real connection string or credentials to source control. The example file contains only a local Windows-authentication connection string.

## Separate JHS, SHS, and college ballots

Close voting before deploying this change. Run the updated `Schema.sql` against the existing `STICollegeElectionDB`, then restart the website. The script adds the eligibility function, updates the submission procedure, and preserves existing ballots.

- Use the SHS strand and grade in the student's **Program & year** field, such as `STEM 11`, `HUMSS 12`, or `SHS 12`. The app also recognizes `Grade 11` and `Grade 12`.
- Use the college program and year for college students, such as `BSIT 1Y1` or `BSBAOM 2Y1`. Use a `COLLEGE` section prefix for college-wide eligibility if the program does not use a recognized code.
- In `dbo.Positions.Program`, use `SCHOOL` for a position shared by JHS and SHS, `JHS` or `SHS` for a division, `GRADE 7` through `GRADE 12` for a single grade, or a strand such as `STEM` for an SHS strand. Blank and `COLLEGE` positions are college-wide. A college program code restricts the position to that program.
- Use sections such as `JHS 10`, `Grade 8 - Section A`, or `STEM 11` so the system can identify the grade. A division or strand by itself can qualify for division-wide, strand, and school-wide positions but does not qualify for a specific grade position.
- A new installation includes **JHS Representative** and **SHS Representative**. The script adds the default representative positions to a closed, unused current election when the corresponding position is missing. Assign candidates from the existing **Candidates** page.
- Signed-in admins can review aggregate turnout at `/admin/school-turnout`. Add `?byGrade=true` to break down the counts by grade. The report includes eligible students and participation totals.

## Election lifecycle

Re-run `Schema.sql` before restarting an upgraded app. It adds the election's opening history and backfills it from the existing open flag and saved voting records.

For concurrent elections, re-run `Schema.sql` before starting the updated app. The migration keeps each existing track's election history together and allows several College or High School elections to run at once. In admin Settings, use **Start a new election** to choose the voting group and create a separate election in Draft.

Re-run `Schema.sql` before using the Senior High strand options. Each strand covers Grades 11 and 12. The roster must identify each student's grade and strand, for example `STEM 11`.

Re-run `Schema.sql` to enable program-specific club elections and shared High School and College ballots. The roster recognizes `ITMAWD` as `MAWD` for voting eligibility.

Re-run `Schema.sql` to enable the Candidates party toolbar. Parties are stored per election and appear as suggestions in the nomination form.

New elections begin in Draft. Admins can edit the ballot, roster, and election details while voting is closed and no votes have been recorded. Use **Settings** to open voting after adding eligible voters and candidates for their groups. Clear **Voting is open** to close voting. An election with no recorded votes can be edited and reopened. An election with recorded votes remains locked after closing and can be archived to configure the next one. The archive retains the original ballots and participation rows and records the final aggregate results separately.

Opening issues one random six-digit code per eligible student, with up to 1,000,000 possible codes per election. Administrators download unused codes from **Voters**. Issued codes remain unchanged when opening is retried. The code is marked used in the same transaction that records participation and saves the secret ballot. Ballot choices have no student ID or voting code.

## Existing JSON data

When the database has no current election, the app imports the existing `%AppData%\StiElection\election2.json` file if present. Existing votes are migrated into anonymous ballots and a separate voter-participation table. After SQL commits the migration, the old JSON file is deleted so its plain-text PINs and voter-linked vote records are not left behind. Keep your own backup only if you need it for recovery, and protect that backup as sensitive data.
