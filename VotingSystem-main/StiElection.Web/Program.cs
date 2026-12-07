using System.Globalization;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.RateLimiting;
using StiElection;

const int schoolYearStartMonth = 6;
var programRepresentativeTitles=Logic.DefaultPositions().Where(position=>position.Program.StartsWith("BS",StringComparison.Ordinal))
    .ToDictionary(position=>position.Title,position=>position.Program,StringComparer.OrdinalIgnoreCase);

if (args.Length > 0 && args[0] is "--validate-roster" or "--import-roster")
{
    if (args.Length == 1) throw new ArgumentException("Provide at least one .xls or .xlsx workbook.");
    var roster = RosterWorkbook.Validate(args.Skip(1));
    foreach (var error in roster.Errors) Console.Error.WriteLine(error);
    Console.WriteLine($"{roster.Students.Count} valid unique students, {roster.Duplicates} identical duplicate rows, {roster.Errors.Count} validation errors.");
    if (roster.Errors.Count > 0)
    {
        Environment.ExitCode = 1;
        return;
    }
    if (args[0] == "--import-roster")
    {
        if (roster.Students.Count == 0) throw new InvalidOperationException("No valid student records were found.");
        var added = new SqlElectionRepository().ImportSchoolRoster(roster.Students);
        Console.WriteLine($"{added} students added. Existing matching student records were retained.");
    }
    return;
}

var importVotersRequested = args.Contains("--import-voters", StringComparer.OrdinalIgnoreCase);
var resetAdminPasswordRequested = args.Contains("--reset-admin-password", StringComparer.OrdinalIgnoreCase);
if (resetAdminPasswordRequested)
{
    if (args.Contains("--import-voters", StringComparer.OrdinalIgnoreCase))
        throw new ArgumentException("Run --reset-admin-password separately from --import-voters.");
    if (Console.IsInputRedirected || Console.IsOutputRedirected)
        throw new InvalidOperationException("Run this command in an interactive terminal so the new password can be entered privately.");

    Console.Write("Administrator ID: ");
    var administratorId = Console.ReadLine()?.Trim() ?? "";
    if (administratorId.Length < 3 || administratorId.Length > 50)
        throw new ArgumentException("The administrator ID must be between 3 and 50 characters.");

    var password = ReadSecret("New password: ");
    if (password.Length < 12)
        throw new ArgumentException("The password must be at least 12 characters.");
    var confirmation = ReadSecret("Confirm new password: ");
    if (!string.Equals(password, confirmation, StringComparison.Ordinal))
        throw new ArgumentException("The passwords did not match.");

    new SqlElectionRepository().ResetAdministratorPassword(administratorId, password);
    Console.WriteLine("Administrator password updated.");
    return;
}

static string ReadSecret(string prompt)
{
    Console.Write(prompt);
    var secret = new StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter)
        {
            Console.WriteLine();
            return secret.ToString();
        }
        if (key.Key == ConsoleKey.Backspace)
        {
            if (secret.Length > 0)
            {
                secret.Length--;
                Console.Write("\b \b");
            }
            continue;
        }
        if (!char.IsControl(key.KeyChar))
        {
            secret.Append(key.KeyChar);
            Console.Write('*');
        }
    }
}

var builder = WebApplication.CreateBuilder(args.Where(arg => !string.Equals(arg, "--import-voters", StringComparison.OrdinalIgnoreCase)).ToArray());
builder.Services.AddDistributedMemoryCache();
builder.Services.AddSession(o =>
{
    o.Cookie.Name = ".StiElection.Session";
    o.Cookie.HttpOnly = true;
    o.Cookie.IsEssential = true;
    o.Cookie.SameSite = SameSiteMode.Lax;
    o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    o.IdleTimeout = TimeSpan.FromHours(8);
});
builder.Services.AddHttpContextAccessor();
builder.Services.AddAntiforgery(o => o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest);
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("sign-in", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 15, Window = TimeSpan.FromMinutes(1) }));
});
builder.Services.AddSingleton<Store>();
var app = builder.Build();
app.UsePathBase("/college");
app.UsePathBase("/school");
app.UsePathBase("/combined");
app.Use(async (context,next) =>
{
    if (context.Request.Path.StartsWithSegments("/elections",out var remainder) &&
        remainder.Value?.Split('/',3) is [_, var id, ..] && Guid.TryParseExact(id,"D",out var seriesId))
    {
        context.Items["election-series"]=seriesId;
        context.Request.PathBase=context.Request.PathBase.Add($"/elections/{id}");
        var path=remainder.Value[(id.Length+1)..];
        context.Request.Path=path.Length>0 ? path : "/";
    }
    await next(context);
});
app.UseRouting();
app.UseRateLimiter();
app.UseSession();
app.UseStaticFiles();
var httpContext = app.Services.GetRequiredService<IHttpContextAccessor>();
var antiforgery = app.Services.GetRequiredService<IAntiforgery>();
var store = app.Services.GetRequiredService<Store>();
using var electionWriteGate = new SemaphoreSlim(1);
var activeElections = new ConcurrentDictionary<Guid,Db>();
string? startupError = "Connecting to the election database.";
if (importVotersRequested)
{
    var db = store.LoadOrSeed();
    if (string.IsNullOrWhiteSpace(Logic.LastVoterImportSummary))
    {
        var imported = Logic.ImportVoters(db);
        if (string.IsNullOrWhiteSpace(Logic.LastVoterImportSummary))
            throw new FileNotFoundException("No voters.tsv file was found. Place it in the repository root and try again.");
        if (imported > 0) store.Save(db, requireEditableBallot: true, updateRoster: true);
    }
    Console.WriteLine(Logic.LastVoterImportSummary);
    return;
}
app.Lifetime.ApplicationStarted.Register(() =>
    _ = Task.Run(() => RecoverElectionDatabaseAsync(app.Lifetime.ApplicationStopping)));
app.Use(async (HttpContext context, RequestDelegate next) =>
{
    var currentError=Volatile.Read(ref startupError);
    if (currentError is null)
    {
        await next(context);
        return;
    }
    if (context.Request.Path == "/health") { context.Response.StatusCode = 503; await context.Response.WriteAsJsonAsync(new { status = "database unavailable" }); return; }
    context.Response.StatusCode = 503;
    context.Response.Headers.CacheControl = "no-store";
    context.Response.ContentType = "text/html; charset=utf-8";
    var refresh = HttpMethods.IsGet(context.Request.Method)
        ? "<meta http-equiv='refresh' content='5'>"
        : "<meta http-equiv='refresh' content='5;url=/'>";
    await context.Response.WriteAsync($"<!doctype html><html><head><meta charset='utf-8'><meta name='viewport' content='width=device-width'>{refresh}<link rel='stylesheet' href='{AssetUrl("site.css")}'><title>Database setup · STI Elections</title></head><body><main class='auth-card'><span class='eyebrow'>DATABASE CONNECTION REQUIRED</span><h1>Waiting for the election database.</h1><p>This page will reload automatically while the app reconnects to SQL Server.</p><div class='alert'>{WebUtility.HtmlEncode(currentError)}</div></main></body></html>");
});

async Task RecoverElectionDatabaseAsync(CancellationToken cancellationToken)
{
    try
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var elections=store.LoadCurrentElections();
                foreach (var election in elections) activeElections[election.Key]=election.Value;
                Volatile.Write(ref startupError,null);
                app.Logger.LogInformation("Election database connection restored.");
                return;
            }
            catch (Exception ex)
            {
                Volatile.Write(ref startupError,ex.Message);
                app.Logger.LogWarning(ex,"Election database startup failed. The app will retry.");
            }
            await Task.Delay(TimeSpan.FromSeconds(10),cancellationToken);
        }
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
}

app.Use(async (context, next) =>
{
    if (HttpMethods.IsPost(context.Request.Method))
    {
        try { await antiforgery.ValidateRequestAsync(context); }
        catch (AntiforgeryValidationException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("This form expired. Reload the page and try again.");
            return;
        }
    }
    await next(context);
});

app.Use(async (context,next) =>
{
    var track=context.Request.PathBase.Value?.Trim('/').ToLowerInvariant();
    if (track=="combined") track="primary";
    else if (track is not ("school" or "college")) track=DefaultElectionTrack();
    if (context.Items["election-series"] is not Guid seriesId)
        seriesId=ElectionsInTrack(track).FirstOrDefault()?.ElectionSeriesId ?? Guid.Empty;
    if (activeElections.IsEmpty)
    {
        context.Items["empty-election"]=new Db { Election=new ElectionInfo { Type="No election", Term="" } };
        if (context.Request.PathBase.HasValue && HttpMethods.IsGet(context.Request.Method))
        {
            context.Response.Redirect(context.Request.Path);
            return;
        }
        await next(context);
        return;
    }
    if (!activeElections.ContainsKey(seriesId))
    {
        context.Response.StatusCode=StatusCodes.Status404NotFound;
        await context.Response.WriteAsync("Election unavailable. Return to the election homepage to choose another election.");
        return;
    }
    context.Items["election-series"]=seriesId;
    var pathBase=context.Request.PathBase.Value ?? "";
    if (pathBase.Length>0)
        context.Response.OnStarting(() =>
        {
            var destination=context.Response.Headers.Location.ToString();
            if (activeElections.ContainsKey(seriesId) && IsElectionPath(destination)) context.Response.Headers.Location=pathBase+destination;
            return Task.CompletedTask;
        });
    await next(context);
});

app.MapGet("/", (HttpContext c) => Results.Content(Home(c), "text/html; charset=utf-8"));
app.MapGet("/login", (HttpContext c,string? role) =>
{
    c.Response.Headers["Cache-Control"]="no-store";
    var passwordChanged=role=="admin" && c.Session.GetString("administrator-password-changed") is not null;
    if (passwordChanged) c.Session.Remove("administrator-password-changed");
    return Results.Content(LoginPage(role=="admin"?"admin":"student",passwordChanged:passwordChanged), "text/html; charset=utf-8");
});
app.MapPost("/login", async (HttpContext c) =>
{
    c.Response.Headers.CacheControl="no-store";
    var form=await c.Request.ReadFormAsync(c.RequestAborted);
    if (V(form,"role")=="admin")
    {
        var id=V(form,"id");
        if (!store.AuthenticateAdministrator(id,V(form,"password")))
            return Results.Content(LoginPage("admin","Those credentials were not accepted."),"text/html; charset=utf-8",statusCode:401);
        c.Session.Clear();
        c.Session.SetString("role","admin");
        c.Session.SetString("user",id);
        return Results.Redirect("/admin");
    }

    IResult StudentError(string message,int status=401) =>
        Results.Content(LoginPage("student",message),"text/html; charset=utf-8",statusCode:status);

    var code=V(form,"code");
    if (!Regex.IsMatch(code,@"\A[0-9]{6}\z"))
        return StudentError("Enter your six-digit voting code.");
    var elections=store.FindElectionsForVotingCode(code);
    if (elections.Count==0) return StudentError("That voting code was not accepted.");
    if (elections.Count>1)
        return StudentError("This code was issued for more than one election. Ask an election administrator for a replacement code.");

    var election=activeElections.Values.FirstOrDefault(item=>item.ElectionId==elections[0]);
    if (election is null) return StudentError("This election is currently unavailable. Try again shortly.",503);
    var unavailable=StudentVotingUnavailableMessage(election);
    if (unavailable.Length>0) return StudentError(unavailable,403);
    var access=store.FindVoterByCode(election.ElectionId,code,out var alreadyUsed);
    if (access is null)
        return StudentError(alreadyUsed ? "This code was already used." : "That voting code was not accepted.");

    c.Session.Clear();
    c.Session.SetString("role","student");
    c.Session.SetString("user",access.StudentId);
    c.Session.SetString("election",election.ElectionId.ToString("D"));
    c.Session.SetString("code-id",access.CodeId.ToString("D"));
    c.Session.SetString("division",access.Division);
    return Results.Redirect(ElectionUrl(election,"ballot"));
}).RequireRateLimiting("sign-in");
app.MapGet("/setup", () => store.AdministratorCount() == 0 ? Results.Content(SetupPage(), "text/html; charset=utf-8") : Results.Redirect("/login?role=admin"));
app.MapPost("/setup", async (HttpContext c) =>
{
    var f=await c.Request.ReadFormAsync(); var id=V(f,"id"); var password=V(f,"password");
    if (store.AdministratorCount()!=0) return Results.Redirect("/login?role=admin");
    if (id.Length<3 || password.Length<12) return Results.Content(SetupPage("Use an administrator ID and a password of at least 12 characters."),"text/html; charset=utf-8",statusCode:400);
    try { store.CreateAdministrator(id,password); c.Session.SetString("role","admin"); c.Session.SetString("user",id); return Results.Redirect("/admin"); }
    catch(Exception ex) { return Results.Content(SetupPage(ex.Message),"text/html; charset=utf-8",statusCode:400); }
});
app.MapGet("/logout", () => Results.Redirect("/"));
app.MapPost("/logout", (HttpContext c) => { c.Session.Clear(); return Results.Redirect("/"); });
app.MapGet("/ballot", (HttpContext c) =>
{
    c.Response.Headers["Cache-Control"]="no-store";
    if (BallotAccess(c) is not { } access) return Results.Redirect("/login?role=student");
    var used=store.GetVotingCodeUse(CurrentElection().ElectionId,access);
    if (used==true) return BallotReceipt(c);
    if (used is null) return Results.Redirect("/login?role=student");
    if (Logic.Phase(CurrentElection())!=VotingPhase.Open) return Results.Redirect("/login?role=student");
    return Results.Content(Ballot(c),"text/html; charset=utf-8");
});
app.MapPost("/ballot", async (HttpContext c) =>
{
    var electionId = CurrentElection().ElectionId;
    if (BallotAccess(c) is not { } access) return Results.Redirect("/login?role=student");
    var used=store.GetVotingCodeUse(electionId,access);
    if (used==true) return BallotReceipt(c);
    if (used is null) return Results.Redirect("/login?role=student");
    if (Logic.Phase(CurrentElection())!=VotingPhase.Open)
    {
        c.Response.Headers["Cache-Control"]="no-store";
        return Results.Redirect("/login?role=student");
    }
    var voter=store.LoadVoter(electionId,access.StudentId);
    if (voter is null || voter.Status!="Active") return Results.Redirect("/login?role=student");
    var form=await c.Request.ReadFormAsync(); var choices=new Dictionary<string,string[]>();
    var positions = VisiblePositions(electionId, voter);
    var candidates = BallotCandidatesByPosition();
    var allowedFields = positions.Where(position => candidates.Contains(position.Id))
        .Select(position => "p_" + position.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
    if (allowedFields.Count == 0 || form.Keys.Any(key =>
        key.StartsWith("p_", StringComparison.OrdinalIgnoreCase) && !allowedFields.Contains(key)))
        return Results.Content(Ballot(c,"The ballot includes a position outside your voting group or program."),"text/html; charset=utf-8",statusCode:400);
    foreach(var position in positions)
    {
        var selected=form["p_"+position.Id]
            .Select(value=>value?.Trim()??"")
            .Where(value=>value.Length>0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var limit=BallotSelectionLimit(position);
        if(selected.Length>limit)
            return Results.Content(Ballot(c,$"Choose up to {limit} candidates for {position.Title}."),"text/html; charset=utf-8",statusCode:400);
        choices[position.Id]=selected;
    }
    try { store.SubmitBallot(electionId,access,choices); }
    catch (Microsoft.Data.SqlClient.SqlException ex) when (ex.Number is >= 51001 and <= 51009)
    {
        if (ex.Number is 51001 or 51003 && store.GetVotingCodeUse(electionId,access)==true) return BallotReceipt(c);
        if (ex.Number is 51001 or 51002) return Results.Redirect("/login?role=student");
        return Results.Content(Ballot(c,ex.Message),"text/html; charset=utf-8",statusCode:400);
    }
    catch (Exception ex)
    {
        app.Logger.LogError("Ballot submission could not be confirmed ({ExceptionType}).", ex.GetType().Name);
        return Results.Content(Ballot(c,"The ballot could not be confirmed. Reload the ballot to check your participation status before retrying."),"text/html; charset=utf-8",statusCode:503);
    }
    await electionWriteGate.WaitAsync();
    try { if (CurrentElection().ElectionId == electionId) store.RefreshVotingData(CurrentElection()); }
    catch (Exception ex)
    {
        app.Logger.LogWarning("Ballot committed, but dashboard data could not be refreshed ({ExceptionType}).", ex.GetType().Name);
    }
    finally { electionWriteGate.Release(); }
    return BallotReceipt(c);
});
app.MapGet("/admin", (HttpContext c) => Auth(c,"admin") ? Results.Content(Admin(c,"dashboard"),"text/html; charset=utf-8") : Results.Redirect("/login?role=admin"));
app.MapGet("/admin/{page}", (HttpContext c,string page) =>
{
    if (!Auth(c,"admin")) return Results.Redirect("/login?role=admin");
    if (page=="settings" && Guid.TryParse(c.Request.Query["election"],out var seriesId) &&
        activeElections.TryGetValue(seriesId,out var selectedElection))
        return Results.Redirect(ElectionUrl(selectedElection,"admin/settings"));
    if (page=="settings" && c.Session.GetString($"voting-code-generation-message:{CurrentElection().ElectionId:D}") is { } generatedMessage)
    {
        c.Session.Remove($"voting-code-generation-message:{CurrentElection().ElectionId:D}");
        return Results.Content(Admin(c,page,generatedMessage,"Voting codes are ready"),"text/html; charset=utf-8");
    }
    if (page=="settings" && c.Session.GetString($"voting-code-status-message:{CurrentElection().ElectionId:D}") is { } codeStatus)
    {
        c.Session.Remove($"voting-code-status-message:{CurrentElection().ElectionId:D}");
        return Results.Content(Admin(c,page,codeStatus,"Voting code status"),"text/html; charset=utf-8");
    }
    var messageKey = page switch { "voters"=>"roster-import-message", "candidates"=>"candidate-import-message", "settings"=>c.Session.GetString("voting-code-reissue-message") is null ? "election-created-message" : "voting-code-reissue-message", _=>null };
    var message = messageKey is null ? "" : c.Session.GetString(messageKey) ?? "";
    if (messageKey is not null && message.Length != 0) c.Session.Remove(messageKey);
    return Results.Content(Admin(c,page,message,rosterSaved:page=="voters" && message.Length>0),"text/html; charset=utf-8");
});
app.MapPost("/admin/change-password", async (HttpContext c) =>
{
    if (!Auth(c,"admin") || c.Session.GetString("user") is not { Length: > 0 } id)
        return Results.Redirect("/login?role=admin");

    c.Response.Headers.CacheControl="no-store";
    IResult Error(string message) =>
        Results.Content(Admin(c,"account-settings",message),"text/html; charset=utf-8",statusCode:400);

    var fields=await c.Request.ReadFormAsync(c.RequestAborted);
    var current=V(fields,"currentPassword");
    var password=V(fields,"newPassword");
    var confirmation=V(fields,"confirmPassword");
    if (current.Length==0) return Error("Enter your current password.");
    if (password.Length<12) return Error("Use at least 12 characters for your new password.");
    if (!string.Equals(password,confirmation,StringComparison.Ordinal))
        return Error("The new password and confirmation must match.");

    try
    {
        if (!store.ChangeAdministratorPassword(id,current,password))
            return Error("The current password could not be verified. Enter your current password and try again.");
    }
    catch (Microsoft.Data.SqlClient.SqlException ex)
    {
        app.Logger.LogError("Administrator password update failed (SQL error {Number}).",ex.Number);
        return Results.Content(Admin(c,"account-settings","The password could not be saved. Try again."),"text/html; charset=utf-8",statusCode:500);
    }

    c.Session.Clear();
    c.Session.SetString("administrator-password-changed","true");
    return Results.Redirect("/login?role=admin");
}).RequireRateLimiting("sign-in");
app.MapPost("/admin/action", async (HttpContext c) =>
{
    if(!Auth(c,"admin")) return Results.Redirect("/login?role=admin");
    var f=await c.Request.ReadFormAsync(); var action=V(f,"action");
    var partyAssignmentJson=action=="candidate-party-assign" &&
        c.Request.Headers.Accept.ToString().Contains("application/json",StringComparison.OrdinalIgnoreCase);
    await electionWriteGate.WaitAsync(c.RequestAborted);
    try {
        if (action=="create-election-track")
        {
            var electionName=V(f,"type");
            var audience=V(f,"audience");
            if (Logic.ElectionClubs.TryGetValue(electionName,out var club) && audience!=club.Audience)
                throw new InvalidOperationException($"Set Who can vote to {AudienceLabel(club.Audience)} for {electionName}.");
            var track=audience switch
            {
                "COLLEGE" => "college",
                _ when Logic.CollegeProgramAudiences.ContainsKey(audience) => "college",
                "ALL" => "primary",
                "SCHOOL" or "JHS" or "SHS" => "school",
                _ when Logic.IsShsStrandAudience(audience) => "school",
                _ => throw new InvalidOperationException("Choose who can vote in the new election.")
            };
            var settings=new ElectionInfo
            {
                Type=electionName, Start=V(f,"start"), End=V(f,"end"),
                StartTime=V(f,"startTime"), EndTime=V(f,"endTime"),
                VoterAudience=audience
            };
            if (settings.Type.Length is 0 or > 100)
                throw new InvalidOperationException("Enter an election name of up to 100 characters.");
            ValidateVotingDates(settings);
            settings.Term=SchoolYearForStartDate(settings.Start);
            var election=store.CreateElectionTrack(track,settings);
            activeElections[election.ElectionSeriesId]=election;
            return Results.Redirect(ElectionUrl(election,"admin/settings"));
        }
        var currentElectionId=CurrentElection().ElectionId;
        if (!Guid.TryParse(V(f,"activeElectionId"),out var formElectionId) || formElectionId!=currentElectionId ||
            (currentElectionId==Guid.Empty && action is not ("voter-add" or "voter-import" or "voter-graduate")))
            throw new InvalidOperationException("The election changed. Reload the page before submitting this form.");
        if (action is "voter-add" or "voter-delete" or "voter-import" or "voter-graduate" &&
            activeElections.Values.Any(election=>election.Open))
            throw new InvalidOperationException("Close voting in all elections before changing the shared voter roster.");
        if (action=="codes-generate")
        {
            if (!Guid.TryParse(V(f,"electionId"), out var electionId) || electionId != CurrentElection().ElectionId)
                throw new InvalidOperationException("The current election changed. Reload Settings before generating codes.");
            if (store.HasGeneratedVotingCodes(electionId))
            {
                var unused=store.GetVotingCodes(electionId).Count;
                c.Session.SetString($"voting-code-status-message:{CurrentElection().ElectionId:D}",unused==0
                    ? "Codes were already generated for this election. There are no unused codes available to download."
                    : $"{unused} unused voting codes are ready. Select Download unused voting codes to get them.");
                return Results.Redirect("/admin/settings");
            }
            var count=store.GenerateVotingCodes(electionId);
            c.Session.SetString($"voting-code-generation-message:{CurrentElection().ElectionId:D}",$"{count} six-digit voting codes were generated. Select Download unused voting codes to get them.");
            return Results.Redirect("/admin/settings");
        }
        if (action=="code-reissue")
        {
            var student=V(f,"id");
            if (student.Length is 0 or > 50) throw new InvalidOperationException("Enter a valid student ID.");
            store.ReissueVotingCode(CurrentElection().ElectionId,student);
            c.Session.SetString("voting-code-reissue-message","Replacement code issued. Download unused voting codes to distribute it privately.");
            return Results.Redirect("/admin/settings");
        }
        if (CurrentElection().Open && (action.StartsWith("candidate-", StringComparison.Ordinal) ||
            action.StartsWith("position-", StringComparison.Ordinal) || action is "voter-add" or "voter-delete" or "voter-import"))
            throw new InvalidOperationException("Close voting before editing the ballot or voter roster.");
        if(action=="position-save")
        {
            var title=V(f,"title");
            var grade=GradeRepresentativeLevel(title);
            var scope=grade is int fixedGrade ? $"GRADE {fixedGrade}" : NamedRepresentativeProgram(title) ?? V(f,"scope");
            var id=V(f,"id");
            var index=id.Length==0 ? CurrentElection().Positions.Count : CurrentElection().Positions.FindIndex(position=>position.Id==id);
            if (index < 0) throw new InvalidOperationException("Position not found.");
            var original=index<CurrentElection().Positions.Count ? CurrentElection().Positions[index] : null;
            var yearLevel=original?.YearLevel;
            if (grade is not null) yearLevel=grade;
            else if (f.ContainsKey("yearLevel") && !TryPositionYearLevel(V(f,"yearLevel"),out yearLevel))
                throw new InvalidOperationException("Choose a valid year level.");
            title = ValidatePositionTitle(title,scope,yearLevel);
            if (CurrentElection().Positions.Any(position => position.Id!=id && position.Title.Equals(title,StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("A position with that name already exists. Use a distinct name for each voting group.");
            var limitText=V(f,"maxSelections");
            var limit=original?.MaxSelections;
            if (limitText.Length>0)
            {
                if (!int.TryParse(limitText,out var requestedLimit) || requestedLimit is <1 or >20)
                    throw new InvalidOperationException("Each voter can pick between 1 and 20 candidates.");
                limit=requestedLimit;
            }
            var updated=new Position { Id=original?.Id ?? "POS-"+Guid.NewGuid().ToString("N")[..10],
                Title=title,Description=original?.Description ?? "",Program=scope,MaxSelections=limit,YearLevel=yearLevel,ShowInWorkspace=true };
            if (original is null) CurrentElection().Positions.Add(updated);
            else CurrentElection().Positions[index]=updated;
            try { store.Save(CurrentElection(),requireEditableBallot:true); }
            catch
            {
                if (original is null) CurrentElection().Positions.RemoveAt(index);
                else CurrentElection().Positions[index]=original;
                throw;
            }
            return Results.Redirect($"/admin/candidates?position={Uri.EscapeDataString(updated.Id)}#positions");
        }
        if(action=="position-delete")
        {
            var id=V(f,"id");
            var position=CurrentElection().Positions.FirstOrDefault(item=>item.Id==id)
                ?? throw new InvalidOperationException("Position not found.");
            if (CurrentElection().Candidates.Any(candidate=>candidate.Pos==id))
                throw new InvalidOperationException("Remove the candidates assigned to this position before deleting it.");
            store.HidePosition(CurrentElection().ElectionId,id);
            position.ShowInWorkspace=false;
            return Results.Redirect("/admin/candidates#positions");
        }
        if(action=="candidate-party-add")
        {
            var name=V(f,"partyName");
            if (name.Length is 0 or > 100)
                throw new InvalidOperationException("Enter a party name of up to 100 characters.");
            store.AddElectionParty(CurrentElection().ElectionId,name);
            return Results.Redirect("/admin/candidates#parties");
        }
        if(action=="candidate-party-remove")
        {
            var name=V(f,"partyName");
            if (name.Length is 0 or >100) throw new InvalidOperationException("Choose a party to remove.");
            var election=CurrentElection();
            store.RemoveElectionParty(election.ElectionId,name);
            foreach (var candidate in election.Candidates.Where(item=>item.GroupDescription.Equals(name,StringComparison.OrdinalIgnoreCase)))
                candidate.GroupDescription="";
            return Results.Redirect("/admin/candidates#parties");
        }
        if(action=="candidate-party-assign")
        {
            var election=CurrentElection();
            var candidate=election.Candidates.FirstOrDefault(item=>item.Id==V(f,"id"))
                ?? throw new InvalidOperationException("Candidate not found.");
            var requested=V(f,"partyName");
            var party=requested.Length==0 ? "" : store.ReadElectionParties(election.ElectionId)
                .FirstOrDefault(name=>name.Equals(requested,StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("Choose a party from this election.");
            var previous=candidate.GroupDescription;
            candidate.GroupDescription=party;
            try { store.Save(election,requireEditableBallot:true); }
            catch { candidate.GroupDescription=previous; throw; }
            if (partyAssignmentJson)
                return Results.Ok(new { party, counts=election.Candidates
                    .Where(item=>item.GroupDescription.Length>0)
                    .GroupBy(item=>item.GroupDescription,StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group=>group.Key,group=>group.Count(),StringComparer.OrdinalIgnoreCase) });
            return Results.Redirect("/admin/candidates");
        }
        if(action=="candidate-add")
        {
            var candidateInput=V(f,"name");
            var audience=CurrentElection().Election.VoterAudience;
            var groupDescription=V(f,"groupDescription");
            if (groupDescription.Length>200) throw new InvalidOperationException("Use up to 200 characters for the group or description.");
            var title=V(f,"positionTitle");
            var position=title.Length==0
                ? CurrentElection().Positions.FirstOrDefault(item=>item.Id==V(f,"position"))
                : CurrentElection().Positions.FirstOrDefault(item=>item.Title.Equals(title,StringComparison.OrdinalIgnoreCase));
            Position? newPosition=null;
            if (position is null)
            {
                var grade=GradeRepresentativeLevel(title);
                var preset=CandidatePositionDefaults().FirstOrDefault(item=>item.Title.Equals(title,StringComparison.OrdinalIgnoreCase));
                var scope = grade is int fixedGrade ? $"GRADE {fixedGrade}" : NamedRepresentativeProgram(title) ?? preset?.Program ?? (audience switch
                {
                    "ALL" => CurrentElection().Positions.Any(item=>item.Program=="ALL") ? "ALL" : "",
                    "SHS_COLLEGE" when title.StartsWith("SHS ", StringComparison.OrdinalIgnoreCase) => "SHS",
                    "SHS_COLLEGE" when title.StartsWith("College ", StringComparison.OrdinalIgnoreCase) => "COLLEGE",
                    "SHS_COLLEGE" => throw new InvalidOperationException("Start a new position name with SHS or College, or set its voting group under Manage ballot positions."),
                    _ when Logic.IsShsStrandAudience(audience) => "SHS",
                    _ when Logic.CollegeProgramAudiences.ContainsKey(audience) => "COLLEGE",
                    _ => audience
                });
                title=ValidatePositionTitle(title,scope,grade);
                position=CurrentElection().Positions.FirstOrDefault(item=>item.Title.Equals(title,StringComparison.OrdinalIgnoreCase));
                if (position is not null && position.Program!=scope)
                    throw new InvalidOperationException("That position name is already used for another voting group. Enter a distinct name.");
                if (position is null)
                    position=newPosition=new Position { Id="POS-"+Guid.NewGuid().ToString("N")[..10],Title=title,Program=scope,
                        Description=preset?.Description ?? "",MaxSelections=preset?.MaxSelections,YearLevel=grade,ShowInWorkspace=true };
            }
            if (!IsPositionAllowed(position.Title,position.Program,position.YearLevel))
                throw new InvalidOperationException("Choose a position that belongs to this election.");
            var name=ResolveCandidateName(candidateInput,store.ReadVoters(CurrentElection().ElectionId),audience,position);
            var upload = f.Files.GetFile("photo");
            var photo = upload is { Length: > 0 } ? await SaveCandidatePhoto(upload) : "";
            var candidate=new Candidate { Id="CAND-"+Guid.NewGuid().ToString("N")[..10],Pos=position.Id,Name=name,
                Av=int.TryParse(V(f,"number"),out var n)?n:0,Photo=photo,GroupDescription=groupDescription };
            try { store.AddCandidate(CurrentElection().ElectionId, candidate, newPosition); }
            catch (Exception ex)
            {
                app.Logger.LogWarning(ex, "Could not save the candidate for election {ElectionId}.", CurrentElection().ElectionId);
                DeleteCandidatePhoto(photo);
                throw;
            }
            if (newPosition is not null) CurrentElection().Positions.Add(newPosition);
            CurrentElection().Candidates.Add(candidate);
            return Results.Redirect("/admin/candidates");
        }
        if(action=="candidate-import")
        {
            var electionId=CurrentElection().ElectionId;
            if (!Guid.TryParse(V(f,"electionId"),out var submittedId) || submittedId!=electionId)
                throw new InvalidOperationException("The current election changed. Reopen Candidates before importing.");
            var workbook=f.Files.GetFile("candidateWorkbook");
            if (workbook is null || workbook.Length is 0 or > 5 * 1024 * 1024 ||
                Path.GetExtension(workbook.FileName).ToLowerInvariant() is not (".xls" or ".xlsx"))
                throw new InvalidOperationException("Choose an .xls or .xlsx candidate workbook up to 5 MB.");
            using var workbookStream=workbook.OpenReadStream();
            var entries=CandidateWorkbook.Read(workbookStream);
            var roster=store.ReadVoters(electionId);
            var candidates=new List<Candidate>(entries.Count);
            foreach (var entry in entries)
            {
                var position=CurrentElection().Positions.FirstOrDefault(p=>IsPositionAllowed(p.Title,p.Program,p.YearLevel) &&
                        p.Title.Equals(entry.Position,StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException($"Row {entry.Row}: choose a position listed in the Election Roster.");
                try
                {
                    candidates.Add(new Candidate
                    {
                        Id="CAND-"+Guid.NewGuid().ToString("N")[..10], Pos=position.Id,
                        Name=ResolveCandidateName(entry.Name,roster,CurrentElection().Election.VoterAudience,position),
                        GroupDescription=entry.GroupDescription, Av=entry.BallotNumber
                    });
                }
                catch (InvalidOperationException ex)
                {
                    throw new InvalidOperationException($"Row {entry.Row}: {ex.Message}",ex);
                }
            }
            store.ImportCandidates(electionId,candidates);
            CurrentElection().Candidates.AddRange(candidates);
            c.Session.SetString("candidate-import-message",$"{candidates.Count} candidates imported.");
            return Results.Redirect("/admin/candidates");
        }
        if(action=="candidate-photo")
        {
            var candidate = CurrentElection().Candidates.FirstOrDefault(x => x.Id == V(f,"id")) ?? throw new InvalidOperationException("Candidate not found.");
            var previousPhoto = candidate.Photo;
            var upload = f.Files.GetFile("photo");
            if (upload is not { Length: > 0 }) throw new InvalidOperationException("Choose a photo before uploading.");
            candidate.Photo = await SaveCandidatePhoto(upload);
            try { store.Save(CurrentElection(), requireEditableBallot: true); }
            catch { DeleteCandidatePhoto(candidate.Photo); candidate.Photo = previousPhoto; throw; }
            DeleteCandidatePhoto(previousPhoto);
            return Results.Redirect("/admin/candidates");
        }
        if(action=="candidate-photo-remove")
        {
            var candidate = CurrentElection().Candidates.FirstOrDefault(x => x.Id == V(f,"id")) ?? throw new InvalidOperationException("Candidate not found.");
            var previousPhoto = candidate.Photo;
            candidate.Photo = "";
            try { store.Save(CurrentElection(), requireEditableBallot: true); }
            catch { candidate.Photo = previousPhoto; throw; }
            DeleteCandidatePhoto(previousPhoto);
            return Results.Redirect("/admin/candidates");
        }
        if(action=="candidate-remove-all")
        {
            var positionTitle=V(f,"position");
            if (positionTitle.Length==0) throw new InvalidOperationException("Choose a position first.");
            var position=CurrentElection().Positions.FirstOrDefault(p=>p.Title.Equals(positionTitle,StringComparison.OrdinalIgnoreCase)) ?? throw new InvalidOperationException("Position not found.");
            store.DeleteCandidatesForPosition(CurrentElection().ElectionId,position.Title);
            CurrentElection().Candidates.RemoveAll(x=>x.Pos==position.Id);
            return Results.Redirect("/admin/candidates");
        }
        if(action=="candidate-delete") { store.DeleteCandidate(CurrentElection().ElectionId,V(f,"id")); CurrentElection().Candidates.RemoveAll(x=>x.Id==V(f,"id")); return Results.Redirect("/admin/candidates"); }
        if(action=="voter-import")
        {
            var files = f.Files.GetFiles("workbooks");
            if (files.Count == 0 || files.Any(file =>
                file.Length == 0 || !new[] { ".xls", ".xlsx" }.Contains(Path.GetExtension(file.FileName),StringComparer.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Choose one or more non-empty .xls or .xlsx workbooks.");
            if (files.Sum(file => file.Length) > 15 * 1024 * 1024)
                throw new InvalidOperationException("Upload up to 15 MB of Excel workbooks at a time.");

            var roster = RosterWorkbook.Validate(files.Select(file =>
                (Name: Path.GetFileName(file.FileName), OpenRead: (Func<Stream>)file.OpenReadStream)));
            if (roster.Errors.Count > 0)
                throw new InvalidOperationException($"{roster.Errors.Count} validation errors. No students were imported. " +
                    string.Join(" • ",roster.Errors.Take(10)) + (roster.Errors.Count > 10 ? " • Additional errors omitted." : ""));
            if (roster.Students.Count == 0)
                throw new InvalidOperationException("No valid student rows were found in the selected workbooks.");

            var electionId = CurrentElection().ElectionId;
            var added = store.ImportSchoolRoster(electionId,roster.Students);
            var message = $"{added} added. {roster.Students.Count-added} existing matches kept. {roster.Duplicates} duplicate rows ignored.";
            try { RefreshSharedRoster(); }
            catch (Exception ex)
            {
                app.Logger.LogWarning(ex,"The roster import committed but the voter list could not be refreshed.");
                message += " The import was saved. Restart the app to refresh the list.";
            }
            c.Session.SetString("roster-import-message",message);
            return Results.Redirect(RosterReturnUrl(f));
        }
        if(action=="voter-add")
        {
            var studentId=V(f,"id");
            var first=V(f,"first");
            var last=V(f,"last");
            var middle=V(f,"middle");
            var suffix=V(f,"suffix");
            var section=V(f,"section");
            if (studentId.Length==0 || first.Length==0 || last.Length==0 || section.Length==0)
                throw new InvalidOperationException("Student ID, first name, last name, and program & year are required.");
            if (studentId.Length>50 || first.Length>100 || last.Length>100 || middle.Length>100 || suffix.Length>20 || section.Length>80)
                throw new InvalidOperationException("One or more voter details exceed the allowed length.");
            var voter=new Voter { Id=studentId, Last=last, First=first, Middle=middle, Suffix=suffix,
                Pin=Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), Section=section, Status="Active" };
            voter.Name=Logic.OriginalName(voter);
            store.AddVoter(currentElectionId,voter);
            try
            {
                RefreshSharedRoster();
            }
            catch (Exception ex) { app.Logger.LogWarning("Voter saved, but division display could not be refreshed ({ExceptionType}).",ex.GetType().Name); }
            c.Session.SetString("roster-import-message","Voter added.");
            return Results.Redirect(RosterReturnUrl(f));
        }
        if (action=="voter-graduate")
        {
            string?[]? selection;
            if (f.ContainsKey("studentId"))
                selection=[V(f,"studentId")];
            else
            {
                try { selection=System.Text.Json.JsonSerializer.Deserialize<string?[]>(V(f,"selected")); }
                catch (System.Text.Json.JsonException) { selection=null; }
            }
            if (selection is not { Length: > 0 } || selection.Any(id=>string.IsNullOrWhiteSpace(id) || id.Length>50))
                throw new InvalidOperationException("Select active students to mark as graduated.");
            var ids=selection.Select(id=>id!.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            store.GraduateVoters(currentElectionId,ids);
            foreach (var election in activeElections.Values)
                foreach (var voter in election.Voters.Where(voter=>ids.Contains(voter.Id))) voter.Status="Graduated";
            c.Session.SetString("roster-import-message",ids.Count==1?"1 student marked as graduated.":$"{ids.Count:N0} students marked as graduated.");
            return Results.Redirect(RosterReturnUrl(f));
        }
        if(action=="voter-delete")
        {
            if (CurrentElection().Open) throw new InvalidOperationException("Voters cannot be removed after voting has started.");
            var studentId=V(f,"id");
            if (studentId.Length==0) throw new InvalidOperationException("Choose a voter first.");
            if (!CurrentElection().Voters.Any(x=>x.Id.Equals(studentId,StringComparison.OrdinalIgnoreCase))) throw new InvalidOperationException("Voter not found.");
            store.DeleteVoter(CurrentElection().ElectionId,studentId);
            foreach (var election in activeElections.Values)
                election.Voters.RemoveAll(x=>x.Id.Equals(studentId,StringComparison.OrdinalIgnoreCase));
            return Results.Redirect("/admin/voters");
        }
        if(action=="delete-election")
        {
            var election=CurrentElection();
            store.DeleteElection(election.ElectionId);
            activeElections.TryRemove(election.ElectionSeriesId,out _);
            c.Session.SetString("election-created-message","Election deleted.");
            return Results.Redirect("/admin/settings");
        }
        if(action=="voting-status")
        {
            var election=CurrentElection();
            var open=V(f,"open")=="on";
            if (open && RoundNeedsName()) throw new InvalidOperationException("Save an election name before opening voting.");
            store.UpdateSettings(election,election.Election,open);
            return Results.Redirect("/admin/settings");
        }
        if(action=="settings")
        {
            var current=CurrentElection().Election;
            var settings = new ElectionInfo { Type=V(f,"type"), Term=V(f,"term"), Start=V(f,"start"), End=V(f,"end"),
                StartTime=f.ContainsKey("startTime") ? V(f,"startTime") : current.StartTime,
                EndTime=f.ContainsKey("endTime") ? V(f,"endTime") : current.EndTime,
                VoterAudience=ReadAudience(f,"audience",current.VoterAudience) };
            if (settings.Type.Length is 0 or > 100 || settings.Term.Length is 0 or > 30)
                throw new InvalidOperationException("Enter an election name of up to 100 characters and a term of up to 30 characters.");
            ValidateVotingDates(settings);
            ValidateTrackAudience(settings.VoterAudience);
            if (Logic.ElectionClubs.TryGetValue(settings.Type,out var club) && settings.VoterAudience!=club.Audience)
                throw new InvalidOperationException($"Set Who can vote to {AudienceLabel(club.Audience)} for {settings.Type}.");
            store.UpdateSettings(CurrentElection(), settings, CurrentElection().Open);
            return Results.Redirect("/admin/settings");
        }
        if(action=="reset-current-round")
        {
            if (!Guid.TryParse(V(f,"previousElectionId"),out var previousId) || previousId!=CurrentElection().ElectionId)
                throw new InvalidOperationException("The current election changed. Review Settings before starting another round.");
            store.StartNewRound(CurrentElection());
            c.Session.SetString("election-created-message","The previous election was saved in Archive. Enter and save an election name for the new round.");
            return Results.Redirect("/admin/settings");
        }
        if (action=="create-election")
            throw new InvalidOperationException("Use the updated New election form to create a separate draft.");
        if(action=="archive")
        {
            var nextType = V(f,"nextType");
            var nextTerm = V(f,"nextTerm");
            var startText = V(f,"nextStart");
            var endText = V(f,"nextEnd");
            if (nextType.Length == 0) throw new InvalidOperationException("Enter the next election type.");
            if (nextTerm.Length == 0) throw new InvalidOperationException("Enter the next school year or term.");
            if (!DateTime.TryParseExact(startText, new[] { "yyyy-MM-dd", "dd/MM/yyyy" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var starts)) throw new InvalidOperationException("Choose a valid voting start date.");
            if (!DateTime.TryParseExact(endText, new[] { "yyyy-MM-dd", "dd/MM/yyyy" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var ends)) throw new InvalidOperationException("Choose a valid voting end date.");
            if (ends.Date < starts.Date) throw new InvalidOperationException("Voting ends cannot be earlier than voting starts.");
            var candidateOption = V(f,"candidateOption");
            if (candidateOption is not ("carry" or "fresh" or "club")) throw new InvalidOperationException("Choose a setup for the next election.");
            if (Regex.IsMatch(nextType, @"\bclub\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                candidateOption = "club";
            if (nextType.Length > 100 || nextTerm.Length > 30)
                throw new InvalidOperationException("Use up to 100 characters for the election name and 30 for the term.");
            var nextElection = new ElectionInfo { Type=nextType, Term=nextTerm,
                Start=starts.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture), End=ends.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture),
                VoterAudience=ReadAudience(f,"nextAudience","ALL") };
            if (candidateOption=="club" && nextElection.VoterAudience=="ALL") nextElection.VoterAudience="SCHOOL";
            ValidateTrackAudience(nextElection.VoterAudience);
            store.ArchiveAndStartNext(CurrentElection(), nextElection, candidateOption, automaticArchive: false);
            c.Session.SetString("election-created-message","New election created in Draft. The previous election is available in Archive.");
            return Results.Redirect("/admin/settings");
        }
        if(action=="publish-results")
        {
            var archive = store.ReadArchives().FirstOrDefault(item => item.Id == V(f,"id"))
                ?? throw new InvalidOperationException("The archived election could not be found.");
            store.PublishArchive(archive.Id, c.Session.GetString("user")!);
            archive.Published = true;
            return Results.Redirect("/admin/archive");
        }
        if(action=="undo-archive") { UndoLatestArchive(); return Results.Redirect("/admin/archive"); }
    } catch(Exception ex) { if (partyAssignmentJson) return Results.BadRequest(new { message=ex is InvalidOperationException ? ex.Message : "Could not save the party." }); var errorPage=action is "create-election" or "create-election-track"?"new-election":action is "archive" or "undo-archive" or "publish-results"?"archive":action.StartsWith("candidate-",StringComparison.Ordinal) || action.StartsWith("position-",StringComparison.Ordinal)?"candidates":action.StartsWith("voter-",StringComparison.Ordinal)?"voters":action is "reset-current-round" or "settings" or "codes-generate" or "code-reissue" or "delete-election" or "voting-status"?"settings":"dashboard"; return Results.Content(Admin(c,errorPage,ex.Message,action=="codes-generate"?"No new codes generated":""),"text/html; charset=utf-8",statusCode:400); }
    finally { electionWriteGate.Release(); }
    return Results.Redirect("/admin");
});
app.MapGet("/health", () => Results.Ok(new { status="ok", election=CurrentElection().Election.Term, track=CurrentElection().ElectionTrack }));
app.MapGet("/admin/voting-codes", (HttpContext c, string? group) =>
{
    if (!Auth(c, "admin")) return Results.Unauthorized();
    c.Response.Headers.CacheControl = "no-store";
    if (string.IsNullOrWhiteSpace(group))
        return Results.Content(Admin(c,"voting-codes"), "text/html; charset=utf-8");
    var codes = store.GetVotingCodes(CurrentElection().ElectionId)
        .Where(code => string.Equals(code.Group,group,StringComparison.OrdinalIgnoreCase)).ToList();
    if (codes.Count == 0) return Results.Redirect("/admin/voting-codes");
    var content = new StringBuilder("Student ID\tProgram or grade\tVoting code\r\n");
    foreach (var row in codes)
        content.AppendLine($"{PlainTextColumn(row.StudentId)}\t{PlainTextColumn(row.Section)}\t{row.Code}");
    var filenameGroup = Regex.Replace(codes[0].Group, "[^a-zA-Z0-9-]+", "-").Trim('-');
    return Results.File(Encoding.UTF8.GetBytes(content.ToString()), "text/plain; charset=utf-8", $"voting-codes-{filenameGroup}.txt");
});
app.MapGet("/admin/school-turnout", (HttpContext c, bool? byGrade) =>
{
    if (!Auth(c, "admin")) return Results.Unauthorized();
    c.Response.Headers.CacheControl = "no-store";
    return Results.Ok(store.GetSchoolTurnout(CurrentElection().ElectionId, byGrade == true));
});
app.MapGet("/admin/position-electorate", (HttpContext c, Guid electionId, string? title, string? scope, string? yearLevel) =>
{
    if (!Auth(c,"admin")) return Results.Unauthorized();
    c.Response.Headers.CacheControl="no-store";
    if (electionId==Guid.Empty || electionId!=CurrentElection().ElectionId) return Results.NotFound();

    var name=title?.Trim() ?? "";
    if (name.Length>150 || !TryPositionYearLevel(yearLevel,out var year)) return Results.BadRequest();
    if (GradeRepresentativeLevel(name) is int grade)
    {
        scope=$"GRADE {grade}";
        year=grade;
    }
    var votingScope=NamedRepresentativeProgram(name) ?? scope ?? "";
    if (!IsPositionAllowed(name,votingScope,year)) return Results.BadRequest();

    return Results.Ok(new { count=store.CountEligiblePositionVoters(electionId,votingScope,year) });
});
app.MapGet("/results/{id}", (string id) =>
{
    if (id.Length > 50 || store.GetPublishedElection(id) is not { } report) return Results.NotFound();
    var positionCards = string.Join("", PositionsWithCandidates(report.Results).Select(position =>
    {
        var highest = position.Candidates.Select(candidate => candidate.Votes).DefaultIfEmpty().Max();
        var tied = position.Candidates.Count(candidate => candidate.Votes == highest);
        var candidates = string.Join("", position.Candidates.OrderByDescending(candidate => candidate.Votes).Select(candidate =>
            $"<div class='result-line'><span>{E(candidate.Name)}{ResultBadge(candidate.Votes,highest,tied,"TOP COUNT")}</span><span>{candidate.Votes}</span></div>"));
        return $"<article class='result-card'><div class='result-title'><h3>{E(position.Position)}</h3><span>{E(position.Program)}</span></div>{candidates}</article>";
    }));
    return Results.Content(Layout("Final results",
        $"<main class='ballot-list'><header class='page-heading'><h1>{E(report.Type)} results</h1><p>{E(report.Term)} · {report.Participated:N0} of {report.Eligible:N0} voted ({TurnoutPercent(report):0.0}%).</p></header><div class='results-grid'>{positionCards}</div></main>",""),
        "text/html; charset=utf-8");
});
app.MapGet("/admin/results/{id}/export", (HttpContext c, string id) =>
{
    if (!Auth(c,"admin")) return Results.Unauthorized();
    if (id.Length > 50 || store.GetPublishedElection(id) is not { } report) return Results.NotFound();
    c.Response.Headers.CacheControl = "no-store";
    var csv = new StringBuilder("Election,Term,Eligible voters,Ballots cast,Turnout percent,Position,Program,Candidate,Votes,Tied for highest count\r\n");
    var summary = string.Join(",", CsvField(report.Type), CsvField(report.Term),
        report.Eligible.ToString(CultureInfo.InvariantCulture), report.Participated.ToString(CultureInfo.InvariantCulture),
        TurnoutPercent(report).ToString("0.0", CultureInfo.InvariantCulture));
    var positions = PositionsWithCandidates(report.Results).ToList();
    if (positions.Count == 0) csv.Append(summary).Append(",,,,,\r\n");
    foreach (var position in positions)
    {
        var prefix = $"{summary},{CsvField(position.Position)},{CsvField(position.Program)}";
        var highest = position.Candidates.Select(candidate => candidate.Votes).DefaultIfEmpty().Max();
        var tie = highest > 0 && position.Candidates.Count(candidate => candidate.Votes == highest) > 1;
        foreach (var candidate in position.Candidates.OrderByDescending(candidate => candidate.Votes))
            csv.Append(prefix).Append(',').Append(CsvField(candidate.Name)).Append(',')
                .Append(candidate.Votes.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(tie && candidate.Votes == highest ? "Yes" : "No").Append("\r\n");
    }
    return Results.File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8", "election-results.csv");
});
app.MapGet("/admin/reset-count", (HttpContext c) => Auth(c,"admin") ? Results.Ok(new { votes = store.GetCurrentVoteCount(CurrentElection().ElectionId) }) : Results.Unauthorized());
app.Run();

IEnumerable<Db> ElectionsInTrack(string track) => activeElections.Values
    .Where(election => election.ElectionTrack==track)
    .OrderBy(election => election.SeriesCreatedAt).ThenBy(election => election.ElectionSeriesId);

string DefaultElectionTrack() => activeElections.Values.Any(election=>election.ElectionTrack=="primary") ? "primary" :
    activeElections.Values.Any(election=>election.ElectionTrack=="college") ? "college" : "school";

Db CurrentElection()
{
    var items=httpContext.HttpContext!.Items;
    return items["empty-election"] is Db empty ? empty : activeElections[(Guid)items["election-series"]!];
}

string ElectionUrl(Db election,string destination) => $"/elections/{election.ElectionSeriesId:D}/{destination}";

void RefreshSharedRoster()
{
    foreach (var election in activeElections.Values)
        election.Voters=store.ReadVoters(election.ElectionId);
}

bool IsElectionPath(string path) => path=="/" || path=="/admin" ||
    path.StartsWith("/admin/",StringComparison.Ordinal) ||
    path.Split('?',2)[0] is "/login" or "/ballot" or "/logout" or "/setup";

bool TrackAllowsAudience(string audience) => CurrentElection().ElectionTrack switch
{
    "college" => audience=="COLLEGE" || Logic.CollegeProgramAudiences.ContainsKey(audience),
    "school" => audience is "SCHOOL" or "JHS" or "SHS" || Logic.IsShsStrandAudience(audience),
    _ => true
};

string ElectionGroupLabel(string track, string audience) => (track, audience) switch
{
    ("college", _) or (_, "COLLEGE") => "College",
    (_, "JHS") => "JHS",
    (_, "SHS") => "SHS",
    _ when Logic.IsShsStrandAudience(audience) => AudienceLabel(audience),
    ("school", _) or (_, "SCHOOL") => "High School",
    (_, "SHS_COLLEGE") => "SHS and College",
    ("primary", _) => "Combined",
    _ => "Unknown voting group"
};

string CurrentElectionGroup() => ElectionGroupLabel(CurrentElection().ElectionTrack,CurrentElection().Election.VoterAudience);

void ValidateTrackAudience(string audience)
{
    if (!TrackAllowsAudience(audience))
        throw new InvalidOperationException("Choose a voting group that belongs to this election.");
}

string ElectionTrackLinks(string workspace)
{
    var destination=workspace=="candidates" ? "admin/candidates" : "admin/dashboard";
    var links=new StringBuilder();
    foreach (var track in new[] { "college", "school", "primary" })
    {
        var elections=ElectionsInTrack(track).ToArray();
        foreach (var election in elections)
        {
            var selected=CurrentElection().ElectionSeriesId==election.ElectionSeriesId ? " aria-current='page'" : "";
            var label=ElectionGroupLabel(track,election.Election.VoterAudience);
            var name=election.Election.Type==Logic.UnnamedRoundType(election.ElectionId) ? "Untitled election" : election.Election.Type;
            var phase=Phase(election);
            links.Append($"<a class='workspace-election' href='{ElectionUrl(election,destination)}'{selected}><span><strong>{E(name)}</strong><small>{E(label)}</small></span><span class='workspace-phase{(phase=="Open"?" workspace-phase-open":"")}'>{phase}</span></a>");
        }
    }
    return links.Length==0 ? "" : $"<nav class='workspace-elections {(workspace=="dashboard"?"workspace-election-grid":"workspace-election-tabs")}' aria-label='Switch election'>{links}</nav>";
}

string SettingsElectionSelector()
{
    var elections=activeElections.Values.OrderBy(e=>e.ElectionTrack).ThenBy(e=>e.SeriesCreatedAt).ToArray();
    if (elections.Length<2) return "";

    var currentSeriesId=CurrentElection().ElectionSeriesId;
    var options=string.Concat(elections.Select(e =>
    {
        var group=ElectionGroupLabel(e.ElectionTrack,e.Election.VoterAudience);
        var name=e.Election.Type==Logic.UnnamedRoundType(e.ElectionId) ? "Untitled election" : e.Election.Type;
        var selected=e.ElectionSeriesId==currentSeriesId?" selected":"";
        return $"<option value='{e.ElectionSeriesId:D}'{selected}>{E(group)} · {E(name)} · {E(e.Election.Term)}</option>";
    }));
    return $"<form method='get' action='/admin/settings' class='settings-election-switch'><select id='settings-election' name='election' aria-label='Switch election' data-switch-election>{options}</select><noscript><button class='button button-outline'>Open election</button></noscript><p class='settings-switch-status' role='status' hidden></p></form>";
}

string NewElectionPanel()
{
    var clubOptions=string.Concat(Logic.ElectionClubs.Select(club=>
        $"<option value='{E(club.Key)}' label='{E(club.Value.Label)}' data-audience='{E(club.Value.Audience)}'></option>"));
    var audiences=new[] { "COLLEGE","SCHOOL","JHS","SHS","ALL" }.Concat(Logic.CollegeProgramAudiences.Keys);
    var options=string.Concat(audiences.Select(audience=>$"<option value='{E(audience)}'>{E(AudienceLabel(audience))}</option>"));
    return "<div class='election-settings-flow'><section class='panel settings-new-card' id='new-election'><h1>New election</h1><p>The election starts in Draft.</p>" +
        "<form method='post' action='/admin/action' class='form settings-form'>" +
        "<input type='hidden' name='action' value='create-election-track'>" +
        "<label>Election name<input name='type' list='election-club-names' placeholder='Enter a name or choose a club' maxlength='100' required></label>" +
        $"<datalist id='election-club-names'>{clubOptions}</datalist>" +
        "<p class='form-note' id='election-club-program' role='status' hidden></p>" +
        $"<label>Who can vote<select name='audience' required>{options}{ShsStrandOptions("")}</select></label>" +
        $"<label>School year<input name='term' value='{E(SchoolYearForStartDate(""))}' data-school-year-start-month='{schoolYearStartMonth}' readonly></label>" +
        VotingDateFields(new ElectionInfo(),optional:true) +
        "<div class='settings-form-actions'><a class='button button-outline' href='/admin/settings'>Cancel</a><button class='button button-dark' type='submit'>Create draft</button></div></form></section></div>";
}

bool Auth(HttpContext c,string role) => c.Session.GetString("role")==role &&
    (role != "student" || c.Session.GetString("election") == CurrentElection().ElectionId.ToString("D"));
VoterCodeSession? BallotAccess(HttpContext context)
{
    if (!Auth(context,"student") || !Guid.TryParse(context.Session.GetString("code-id"),out var codeId)
        || context.Session.GetString("user") is not { } student || context.Session.GetString("division") is not { } division)
        return null;
    return new VoterCodeSession(student,codeId,division);
}

IResult BallotReceipt(HttpContext context)
{
    context.Session.Clear();
    context.Response.Headers.CacheControl = "no-store";
    return Results.Content(Layout("Ballot submitted",
        "<section class='hero compact'><span class='eyebrow'>BALLOT RECEIVED</span><h1>Thank you for voting.</h1><p>Your selections were submitted anonymously.</p><a class='button' href='/login?role=student'>Next student sign in</a></section>",""),
        "text/html; charset=utf-8");
}
Voter? FindVoter(string id) => string.IsNullOrWhiteSpace(id) ? null : store.LoadVoter(CurrentElection().ElectionId,id);
string E(string? s)=>WebUtility.HtmlEncode(s ?? "");
string PlainTextColumn(string text) => Regex.Replace(text, @"[\t\r\n]", " ");
string CsvField(string text)
{
    if ((text.TrimStart().FirstOrDefault() is '=' or '+' or '-' or '@') || text.StartsWith('\t') || text.StartsWith('\r'))
        text = "'" + text;
    return "\"" + text.Replace("\"", "\"\"") + "\"";
}
decimal TurnoutPercent(PublishedElection election) =>
    election.Eligible == 0 ? 0 : Math.Round(election.Participated * 100m / election.Eligible, 1);
IEnumerable<ArchivedResult> PositionsWithCandidates(IEnumerable<ArchivedResult> results) =>
    results.Where(position => position.Candidates is { Count: > 0 });
string V(IFormCollection f,string key)=>f.TryGetValue(key,out var v)?v.ToString().Trim():"";
string RosterReturnUrl(IFormCollection form)
{
    var filters=new[] { ("program",V(form,"returnProgram")),("year",V(form,"returnYear")),("query",V(form,"returnQuery")) };
    return "/admin/voters"+QueryString.Create(filters.Where(filter=>filter.Item2.Length is >0 and <=200)
        .Select(filter=>KeyValuePair.Create<string,string?>(filter.Item1,filter.Item2)));
}
string ReadAudience(IFormCollection form, string field, string fallback)
{
    if (!form.ContainsKey(field)) return fallback;
    var audience = V(form,field);
    return audience == fallback || Logic.ElectionAudiences.ContainsKey(audience) ? audience :
        throw new InvalidOperationException("Choose a valid group under Who can vote.");
}

string AudienceField(string name, string selected)
{
    var existing = Logic.ElectionAudiences.ContainsKey(selected) ? "" :
        $"<option value='{E(selected)}' selected hidden>Current setting: {E(selected)}</option>";
    var options = string.Join("", Logic.ElectionAudiences.Where(option=>TrackAllowsAudience(option.Key) && !Logic.IsShsStrandAudience(option.Key)).Select(option =>
        $"<option value='{E(option.Key)}'{(option.Key==selected?" selected":"")}>{E(option.Value)}</option>"));
    return $"<label>Who can vote<select name='{name}'>{existing}{options}{(TrackAllowsAudience("SHS") ? ShsStrandOptions(selected) : "")}</select></label>";
}

string ShsStrandOptions(string selected) =>
    "<optgroup label='Senior High strands (Grades 11 and 12)'>" +
    string.Concat(Logic.ShsStrandAudiences.Where(option=>option.Key.StartsWith("SHS:",StringComparison.Ordinal))
        .Select(option=>$"<option value='{E(option.Key)}'{(option.Key==selected?" selected":"")}>{E(option.Value)}</option>")) +
    "</optgroup>" +
    (Logic.IsShsStrandAudience(selected) && !selected.StartsWith("SHS:",StringComparison.Ordinal)
        ? $"<option value='{E(selected)}' selected>{E(AudienceLabel(selected))}</option>" : "");
List<Position> OrderedPositions(IEnumerable<Position> positions)=>Logic.OrderPositions(positions);
ILookup<string,Candidate> BallotCandidatesByPosition() =>
    CurrentElection().Candidates.ToLookup(candidate=>candidate.Pos,StringComparer.OrdinalIgnoreCase);
string[] PositionScopes() => new[] { "", "ALL", "COLLEGE", "SCHOOL", "JHS", "SHS", "GRADE 7", "GRADE 8", "GRADE 9", "GRADE 10", "GRADE 11", "GRADE 12",
    "BSAIS", "BSBA", "BSBAOM", "BSCPE", "BSHM", "BSIT", "BSTM", "ABM", "ASSH", "BE", "HUMSS", "ICT", "MAWD", "STEM", "GAS", "TVL" };
IEnumerable<string> RepresentativeProgramScopes() => PositionScopes().Where(scope=>scope.StartsWith("BS",StringComparison.Ordinal) ||
    scope is "JHS" or "SHS" || Logic.IsShsStrandAudience($"SHS:{scope}"));

bool IsPositionScopeAllowed(string scope)
{
    if (!PositionScopes().Contains(scope)) return false;
    var election=CurrentElection();
    if (scope=="ALL") return election.Election.VoterAudience=="ALL";
    var collegeScope=scope is "" or "COLLEGE" || scope.StartsWith("BS",StringComparison.Ordinal);
    if ((election.ElectionTrack=="college" && !collegeScope) || (election.ElectionTrack=="school" && collegeScope))
        return false;
    return Logic.AudienceAllowsPositionScope(election.Election.VoterAudience,scope);
}

bool IsPositionAllowed(string title,string scope,int? yearLevel)
{
    if (!IsPositionScopeAllowed(scope) || !NamedRepresentativeScopes(title).All(IsPositionScopeAllowed))
        return false;
    return yearLevel switch
    {
        >= 1 and <= 4 => IsPositionScopeAllowed("COLLEGE") && (scope is "" or "ALL" or "COLLEGE" || scope.StartsWith("BS",StringComparison.Ordinal)),
        >= 7 and <= 12 => IsPositionScopeAllowed($"GRADE {yearLevel}") &&
            (scope is not ("" or "COLLEGE") && !scope.StartsWith("BS",StringComparison.Ordinal)) &&
            (!scope.StartsWith("GRADE ",StringComparison.Ordinal) || scope==$"GRADE {yearLevel}") &&
            (scope!="JHS" || yearLevel<=10) && (scope!="SHS" || yearLevel>=11) &&
            (!Logic.IsShsStrandAudience($"SHS:{scope}") || yearLevel>=11),
        null => true,
        _ => false
    };
}

static bool TryPositionYearLevel(string? text,out int? yearLevel)
{
    yearLevel=null;
    if (string.IsNullOrEmpty(text)) return true;
    if (!int.TryParse(text,out var year) || year is not (>=1 and <=4 or >=7 and <=12)) return false;
    yearLevel=year;
    return true;
}

string ValidatePositionTitle(string title,string scope,int? yearLevel)
{
    if (title.Length>0 && CurrentElection().Election.VoterAudience=="SHS_COLLEGE" && scope is "SHS" or "COLLEGE")
    {
        var prefix=scope=="SHS"?"SHS ":"College ";
        if (!title.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)) title=prefix+title;
    }
    if (title.Length is 0 or > 150)
        throw new InvalidOperationException("Enter a position name of up to 150 characters.");
    if (!IsPositionAllowed(title,scope,yearLevel))
        throw new InvalidOperationException($"Choose a position, program or strand, and year level allowed for {AudienceLabel(CurrentElection().Election.VoterAudience)}.");
    return title;
}

string CandidatePositionFields()
{
    var choices=CurrentElection().Positions.Concat(CandidatePositionDefaults())
        .DistinctBy(position=>position.Title,StringComparer.OrdinalIgnoreCase)
        .Where(position=>IsPositionAllowed(position.Title,position.Program,position.YearLevel));
    var titles = string.Join("", OrderedPositions(choices)
        .Select(position=>
        {
            var rule=CandidatePositionRule(position);
            return $"<option value='{E(position.Title)}' data-division='{E(rule.Division)}' data-program='{E(rule.Program)}' data-year='{rule.Year}'></option>";
        }));
    return $"<label>Position<input name='positionTitle' list='candidate-position-options' placeholder='Choose or type a position' maxlength='150' required>" +
        $"<datalist id='candidate-position-options'>{titles}</datalist></label>";
}

IEnumerable<Position> CandidatePositionDefaults()
{
    var election=CurrentElection();
    return Logic.ElectionPositionDefaults(election.ElectionTrack,election.Election.VoterAudience)
        .Where(position=>IsPositionAllowed(position.Title,position.Program,position.YearLevel));
}

IEnumerable<string> NamedRepresentativeScopes(string title)
{
    if (!IsRepresentative(title)) yield break;
    if (programRepresentativeTitles.TryGetValue(title,out var program)) yield return program;
    if (GradeRepresentativeLevel(title) is int grade) yield return $"GRADE {grade}";
    foreach (var scope in RepresentativeProgramScopes())
    {
        var token=scope=="MAWD" ? "(?:IT)?MAWD" : scope;
        if (Regex.IsMatch(title,$@"\b{token}\b",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant))
            yield return scope;
    }
}

string? NamedRepresentativeProgram(string title) => NamedRepresentativeScopes(title)
    .FirstOrDefault(scope=>scope.StartsWith("BS",StringComparison.Ordinal) ||
        Logic.IsShsStrandAudience($"SHS:{scope}"));

static int? GradeRepresentativeLevel(string title)
{
    if (!IsRepresentative(title)) return null;
    var match=Regex.Match(title,@"\b(?:Grade|Gr\.?)\s*(7|8|9|10|11|12)\b",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    return match.Success ? int.Parse(match.Groups[1].Value,CultureInfo.InvariantCulture) : null;
}

static bool IsRepresentative(string title) =>
    Regex.IsMatch(title,@"\b(?:Representative|Rep)\b",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);

(string Division,string Program,int? Year) CandidatePositionRule(Position position)
{
    var representative=IsRepresentative(position.Title);
    var year=representative ? position.YearLevel : null;
    if (GradeRepresentativeLevel(position.Title) is int grade)
        return (grade<=10 ? "JHS" : "SHS","",grade);

    var scope=NamedRepresentativeProgram(position.Title) ?? position.Program;
    if (scope.StartsWith("BS",StringComparison.Ordinal)) return ("COLLEGE",scope,year);
    if (!representative) return ("","",null);

    // A named school division also applies to older positions that were saved with a broad scope.
    var division=Regex.Match(position.Title,@"^(JHS|SHS)\s+Representative$",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    if (division.Success) return (division.Groups[1].Value.ToUpperInvariant(),"",year);
    if (scope.StartsWith("GRADE ",StringComparison.Ordinal) &&
        int.TryParse(scope.AsSpan(6),NumberStyles.None,CultureInfo.InvariantCulture,out grade))
        return (grade<=10 ? "JHS" : "SHS","",grade);
    if (Logic.IsShsStrandAudience($"SHS:{scope}")) return ("SHS",scope,year);
    return (scope switch { "" or "COLLEGE"=>"COLLEGE","JHS" or "SHS" or "SCHOOL"=>scope,_=>"" },"",year);
}

bool CandidateMatchesPosition(Voter voter,(string Division,string Program,int? Year) rule) =>
    (rule.Division.Length==0 ||
        (rule.Division=="SCHOOL" ? voter.VotingDivision is "JHS" or "SHS" : voter.VotingDivision==rule.Division)) &&
    (rule.Program.Length==0 || voter.VotingProgramCode==rule.Program ||
        (rule.Program=="BSBA" && voter.VotingProgramCode=="BSBAOM")) &&
    (rule.Year is null || RosterYear(voter)==rule.Year);

string AudienceLabel(string audience) => Logic.ElectionAudiences.GetValueOrDefault(audience,audience);

bool CandidateMatchesAudience(Voter voter,string audience) => audience switch
{
    "ALL" => true,
    "SCHOOL" => voter.VotingDivision is "JHS" or "SHS",
    "SHS_COLLEGE" => voter.VotingDivision is "SHS" or "COLLEGE",
    "JHS" or "SHS" or "COLLEGE" => voter.VotingDivision==audience,
    "BSBA_BSAIS" => voter.VotingDivision=="COLLEGE" && voter.VotingProgramCode is "BSBA" or "BSBAOM" or "BSAIS",
    "BSHM" or "BSIT" => voter.VotingDivision=="COLLEGE" && voter.VotingProgramCode==audience,
    _ when Logic.IsShsStrandAudience(audience) =>
        voter.VotingDivision=="SHS" && voter.GradeLevel is 11 or 12 &&
        (audience==$"SHS:{voter.VotingProgramCode}" || audience==$"SHS{voter.GradeLevel}:{voter.VotingProgramCode}"),
    _ => (voter.VotingDivision is "JHS" or "SHS") &&
        voter.GradeLevel is int grade && audience==$"GRADE {grade}"
};

string ResolveCandidateName(string candidateInput,IReadOnlyList<Voter> roster,string audience,Position position)
{
    if (candidateInput.Length is 0 or > 200)
        throw new InvalidOperationException("Enter a student number or candidate name of up to 200 characters.");
    var student=roster.FirstOrDefault(voter =>
        string.Equals(voter.Id,candidateInput,StringComparison.OrdinalIgnoreCase));
    var rule=CandidatePositionRule(position);
    var needsRoster=IsRepresentative(position.Title) || rule.Program.Length>0;
    if (student is null && (audience!="ALL" || needsRoster))
    {
        var nameKey=RosterNameKey(candidateInput);
        var matches=roster.Where(voter =>
            string.Equals(RosterNameKey(voter.Name),nameKey,StringComparison.OrdinalIgnoreCase) ||
            string.Equals(RosterNameKey(CandidateStudentName(voter)),nameKey,StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        if (matches.Length > 1)
            throw new InvalidOperationException("More than one student matches that name. Enter the student number.");
        student=matches.SingleOrDefault();
    }
    if (student is not null && student.Status!="Active")
        throw new InvalidOperationException("That student is inactive in the voter roster.");
    if (needsRoster && (student is null || !CandidateMatchesPosition(student,rule)))
    {
        var group=rule.Program.Length>0 ? rule.Program : rule.Division switch
        {
            "JHS"=>"Junior High School","SHS"=>"Senior High School","SCHOOL"=>"High School","COLLEGE"=>"Tertiary",_=>""
        };
        if (rule.Year is int year)
            group=year>=7 || group.Length==0 ? YearLevelLabel(year) : $"{group} {YearLevelLabel(year)}";
        throw new InvalidOperationException($"Choose an active{(group.Length>0?$" {group}":" roster")} student for {position.Title}.");
    }
    if (audience!="ALL" && (student is null || !CandidateMatchesAudience(student,audience)))
        throw new InvalidOperationException($"Under Who can vote, this election is set to {AudienceLabel(audience)}. Choose an active student from that group.");
    var name=CandidateNameText(student is null ? candidateInput : CandidateStudentName(student));
    if (name.Length is 0 or > 200) throw new InvalidOperationException("Enter a candidate name of up to 200 characters.");
    return name;
}

string CandidateNameField(IEnumerable<Voter> voters)
{
    var audience=CurrentElection().Election.VoterAudience;
    var names = voters.Where(voter => voter.Status=="Active" && CandidateMatchesAudience(voter,audience))
        .Select(voter => (voter.Id, Name: CandidateNameText(CandidateStudentName(voter)),
            Section: CandidateProgramText(voter), Program: voter.VotingProgramCode,Division:voter.VotingDivision,Year:RosterYear(voter)))
        .Where(student=>!string.IsNullOrWhiteSpace(student.Name))
        .Distinct()
        .OrderBy(student=>student.Name).ThenBy(student=>student.Section);
    var options = string.Join("",names.Select(student=>
        $"<option value='{E(student.Name)}' label='{E(student.Id)} · {E(student.Section)}' data-program='{E(student.Program)}' data-division='{E(student.Division)}' data-year='{student.Year}'></option>"));
    return "<label>Candidate name<input name='name' list='candidate-student-names' " +
        "placeholder='Student name or number' maxlength='200' autocomplete='off' required>" +
        $"<datalist id='candidate-student-names'>{options}</datalist></label>";
}

string CandidateStudentName(Voter voter) => voter.First.Length==0 ? voter.Name :
    string.Join(" ",new[] { voter.First,voter.Middle,voter.Last,voter.Suffix }
        .Where(part=>!string.IsNullOrWhiteSpace(part)));

string RosterNameKey(string name) => Regex.Replace(name.Normalize(),@"[\s,]+"," ").Trim();

string CandidateProgramText(Voter voter) =>
    voter.VotingDivision=="JHS" && voter.GradeLevel is >= 7 and <= 10
        ? $"JHS (Grade {voter.GradeLevel})"
        : voter.VotingDivision=="SHS" ? $"SHS · {voter.Section.Trim()}" : voter.Section.Trim();

Dictionary<string,string> CandidatePrograms(IEnumerable<Voter> voters) =>
    voters.SelectMany(voter => new[] { voter.Name, CandidateStudentName(voter) }
            .Select(name => (Name:RosterNameKey(name),Program:CandidateProgramText(voter))))
        .Where(entry=>entry.Name.Length!=0)
        .GroupBy(entry=>entry.Name,StringComparer.OrdinalIgnoreCase)
        .Select(group=>(Name:group.Key,Programs:group.Select(entry=>entry.Program)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray()))
        .Where(group=>group.Programs is [{ Length: > 0 }])
        .ToDictionary(group=>group.Name,group=>group.Programs[0],StringComparer.OrdinalIgnoreCase);

string CandidateGroupText(Candidate candidate) => string.IsNullOrWhiteSpace(candidate.GroupDescription) ? "" :
    $"<small class='candidate-group'>{E(candidate.GroupDescription)}</small>";

string CandidatePartyField(Candidate candidate,IReadOnlyList<string> parties)
{
    var current=candidate.GroupDescription;
    var options=string.Concat(parties.Select(party=>$"<option value='{E(party)}'{(party.Equals(current,StringComparison.OrdinalIgnoreCase)?" selected":"")}>{E(party)}</option>"));
    if (current.Length>0 && !parties.Contains(current,StringComparer.OrdinalIgnoreCase))
        options=$"<option value='{E(current)}' selected disabled>{E(current)}</option>"+options;
    return $"<form method='post' action='/admin/action' class='candidate-party-assignment'><input type='hidden' name='action' value='candidate-party-assign'><input type='hidden' name='id' value='{E(candidate.Id)}'><select name='partyName' aria-label='Party for {E(candidate.Name)}'><option value=''>Independent</option>{options}</select><small class='form-note' role='status'></small><noscript><button class='button button-outline'>Save party</button></noscript></form>";
}

string CandidateNameText(string name)
{
    if (name.Any(char.IsUpper) && name.Any(char.IsLower)) return name;
    var titleCase = Regex.Replace(name.ToLowerInvariant(), @"(?<!\p{L})\p{L}",
        match => match.Value.ToUpperInvariant());
    return Regex.Replace(titleCase, @"(?<=\s)(Ii|Iii|Iv|Vi|Vii|Viii|Ix|Xi|Xii)\.?\z",
        match => match.Value.ToUpperInvariant());
}

string PositionManagementPanel()
{
    var positions = OrderedPositions(CurrentElection().Positions);
    var selectedId=httpContext.HttpContext!.Request.Query["position"].ToString();
    var selectedPosition=positions.FirstOrDefault(position=>position.Id==selectedId);
    var electorates=store.GetPositionElectorates(CurrentElection().ElectionId);
    var candidateCounts=BallotCandidatesByPosition();
    var savedIds=positions.Select(position=>position.Id).ToHashSet(StringComparer.Ordinal);
    var choices=OrderedPositions(positions.Concat(CandidatePositionDefaults())
        .DistinctBy(position=>position.Title,StringComparer.OrdinalIgnoreCase));
    var positionOptions=string.Concat(choices.Select(position =>
    {
        var saved=savedIds.Contains(position.Id);
        var available=IsPositionAllowed(position.Title,position.Program,position.YearLevel);
        return $"<option value='{E(position.Title)}' data-id='{(saved?E(position.Id):"")}' data-scope='{E(position.Program)}' data-year='{position.YearLevel}' data-limit='{BallotSelectionLimit(position)}' data-voters='{electorates.GetValueOrDefault(position.Id)}' data-candidates='{candidateCounts[position.Id].Count()}' data-on-ballot='{(position.ShowInWorkspace?"true":"false")}'{(available?"":" disabled")}></option>";
    }));
    var scopeOptions = string.Concat(PositionScopes().Where(IsPositionScopeAllowed)
        .Select(scope=>$"<option value='{E(scope)}'>{E(PositionScopeLabel(scope))}</option>"));
    var tertiaryYears=IsPositionScopeAllowed("COLLEGE") ? $"<optgroup label='Tertiary'>{YearLevelOptions(Enumerable.Range(1,4))}</optgroup>" : "";
    var grades=Enumerable.Range(7,6).Where(grade=>IsPositionScopeAllowed($"GRADE {grade}")).ToArray();
    var schoolYears=grades.Length==0 ? "" : $"<optgroup label='High School'>{YearLevelOptions(grades)}</optgroup>";
    return $"""
        <section class='position-editor' id='positions' aria-labelledby='position-editor-title'>
          <h2 id='position-editor-title'>Edit position</h2>
          <form method='post' action='/admin/action' class='form' id='position-form' data-election-id='{CurrentElection().ElectionId:D}'>
            <input type='hidden' name='action' value='position-save'>
            <input type='hidden' name='id' value='{E(selectedPosition?.Id)}'>
            <div class='position-picker'>
              <label>Position<input name='title' list='editable-position-options' data-representatives='{E(System.Text.Json.JsonSerializer.Serialize(programRepresentativeTitles))}' data-representative-scopes='{E(string.Join(",",RepresentativeProgramScopes()))}' value='{E(selectedPosition?.Title)}' placeholder='Choose or type a position' maxlength='150' autocomplete='off' required></label>
              <button class='position-picker-toggle' type='button' aria-label='Show available positions' aria-controls='position-picker-list' aria-expanded='false' hidden>▾</button>
              <div class='position-picker-list' id='position-picker-list' aria-label='Available positions' role='group' hidden></div>
            </div>
            <datalist id='editable-position-options'>{positionOptions}</datalist>
            <label>Who can vote<select name='scope'>{scopeOptions}</select></label>
            <label>Year level<select name='yearLevel'><option value=''>All year levels</option>{tertiaryYears}{schoolYears}</select></label>
            <label>Each voter can pick<input type='number' name='maxSelections' min='1' max='20' value='1' required></label>
            <p class='position-electorate' role='status' hidden></p>
            <div class='position-editor-actions'>
              <button class='button button-outline' type='button' data-new-position hidden>New position</button>
              <button class='button button-outline' type='button' data-close-position-editor hidden>Cancel</button>
              <button class='button button-dark' type='submit'>Save position</button>
            </div>
          </form>
          <div class='position-editor-candidates' hidden>
            <p class='position-candidate-count'></p>
            <button class='button button-outline' type='button' data-nominate>Nominate a candidate</button>
          </div>
          <form method='post' action='/admin/action' id='position-delete' hidden onsubmit="return confirm('Remove this empty position from the ballot? It will still be available in the position list.')">
            <input type='hidden' name='action' value='position-delete'>
            <input type='hidden' name='id'>
            <button class='link-danger' type='submit'>Remove from ballot</button>
          </form>
        </section>
        """;
}
string YearLevelLabel(int year) => year<=4 ? $"Year {year}" : $"Grade {year}";
string YearLevelOptions(IEnumerable<int> years) => string.Concat(years.Select(year=>
    $"<option value='{year}'>{YearLevelLabel(year)}</option>"));
List<Position> VisiblePositions(Guid electionId, Voter voter)
{
    var ids = store.GetEligiblePositionIds(electionId, voter.Section);
    return OrderedPositions(CurrentElection().Positions.Where(p => ids.Contains(p.Id)));
}
int BallotSelectionLimit(Position p)=>p.MaxSelections ?? (p.Title switch { "Business Manager" or "Peace Officer"=>2, "Creative Team Member"=>4, _=>1 });
string BallotPositionTitle(Position position)
{
    var prefix = position.Program=="SHS" ? "SHS " : position.Program=="COLLEGE" ? "College " : "";
    return CurrentElection().Election.VoterAudience=="SHS_COLLEGE" && position.Title.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)
        ? position.Title[prefix.Length..] : position.Title;
}
string Phase(Db? election = null)=> Logic.Phase(election ?? CurrentElection()) switch { VotingPhase.Draft=>"Draft", VotingPhase.Open=>"Open", VotingPhase.Closed=>"Closed", VotingPhase.Soon=>"Coming soon", _=>"Ended" };
string StudentVotingUnavailableMessage(Db election)=> Logic.Phase(election) switch
{
    VotingPhase.Closed=>"Voting is closed. Please come back and log in when voting opens.",
    VotingPhase.Draft=>"Voting has not opened yet. Please log in when voting opens.",
    VotingPhase.Soon=>"Voting has not opened yet. Please log in when voting opens.",
    VotingPhase.Ended=>"This election has ended. Please come back when the next voting period opens.",
    _=>""
};

bool IsOptionalDate(string text) => text.Length == 0 ||
    DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

string SchoolYearForStartDate(string start)
{
    var date=DateOnly.TryParseExact(start,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var parsed)
        ? parsed : DateOnly.FromDateTime(Logic.PhilippineNow());
    var firstYear=date.Month>=schoolYearStartMonth ? date.Year : date.Year-1;
    return FormattableString.Invariant($"{firstYear:0000}-{firstYear+1:0000}");
}

void ValidateVotingDates(ElectionInfo election)
{
    if (!IsOptionalDate(election.Start) || !IsOptionalDate(election.End) ||
        (election.Start.Length > 0 && election.End.Length > 0 && string.CompareOrdinal(election.Start,election.End)>0))
        throw new InvalidOperationException("Enter valid voting dates with the start date on or before the end date.");
    if ((election.StartTime.Length>0 && election.Start.Length==0) ||
        (election.EndTime.Length>0 && election.End.Length==0))
        throw new InvalidOperationException("Choose a date for each voting time you enter.");
    if (!IsOptionalTime(election.StartTime) || !IsOptionalTime(election.EndTime))
        throw new InvalidOperationException("Enter valid voting times.");
    if (election.Start==election.End && election.EndTime.Length>0 &&
        string.CompareOrdinal(election.StartTime.Length==0 ? "00:00" : election.StartTime,election.EndTime)>=0)
        throw new InvalidOperationException("Enter an end time later than the start time for same-day voting.");
}

static bool IsOptionalTime(string value) =>
    value.Length==0 || TimeOnly.TryParseExact(value,"HH:mm",CultureInfo.InvariantCulture,DateTimeStyles.None,out _);

string VotingDateFields(ElectionInfo election,bool optional=false) => $"""
    <div class='two-fields voting-date-time-fields'>
      <div>
        <label>Start date{(optional?" (optional)":"")}<input type='date' name='start' value='{E(election.Start)}'></label>
        <label>Start time (optional)<input type='time' name='startTime' value='{E(election.StartTime)}' aria-describedby='voting-time-zone'></label>
      </div>
      <div>
        <label>End date{(optional?" (optional)":"")}<input type='date' name='end' value='{E(election.End)}'></label>
        <label>End time (optional)<input type='time' name='endTime' value='{E(election.EndTime)}' aria-describedby='voting-time-zone'></label>
      </div>
    </div>
    <p class='form-note' id='voting-time-zone'>Philippine time (UTC+8)</p>
    """;

string Home(HttpContext c)
{
    var needsSetup=store.AdministratorCount()==0;
    var hasElection=CurrentElection().ElectionId!=Guid.Empty;
    var voterElection=c.Session.GetString("role")=="student" && Guid.TryParse(c.Session.GetString("election"),out var id)
        ? activeElections.Values.FirstOrDefault(election=>election.ElectionId==id) : null;
    var admin=Auth(c,"admin");
    var (destination,label,intro)=(needsSetup,admin,hasElection,voterElection) switch
    {
        (true,_,_,_) => ("/setup","Set up election","Create the administrator account to get started."),
        (_,true,_,_) => ("/admin","Open dashboard","Manage elections and track participation from the dashboard."),
        (_,_,false,_) => ("/admin","Administrator access","Voting will be available when an election is created."),
        (_,_,_,{ } election) => (ElectionUrl(election,"ballot"),"Continue to ballot","Return to your ballot to make your selections."),
        _ => ("/login?role=student","Vote Now","It's your campus, your community, and your future. Take your chance to make a difference.")
    };
    return Layout("Election",$"""
        <main class='election-public'>
          <section class='voting-hero' aria-labelledby='voting-home-title'>
          <div class='voting-hero-copy'>
            <span class='public-label'>Student voting</span>
            <h1 id='voting-home-title'>Don't Just Watch. <br><em>Make a Choice.</em></h1>
            <p class='voting-hero-subheadline'>Your Vote. Your Impact.</p>
            <p>{E(intro)}</p>
            <a class='public-button public-button-yellow' href='{E(destination)}'>{label}<span aria-hidden='true'>→</span></a>
          </div>
          <div class='voting-illustration' aria-hidden='true'>
            <div class='ballot-orbit'></div>
            <div class='ballot-illustration-card'>
              <div><span class='public-check'>✓</span><strong>Ballot</strong></div>
              <div class='ballot-strokes'><span class='ballot-stroke'></span><span class='ballot-stroke'></span><span class='ballot-stroke'></span></div>
            </div>
            {VotingCodeTicket()}
          </div>
          </section>
          {(hasElection ? """
          <section class='voting-steps' aria-label='How to vote'>
            <article><h2>Get your voting code</h2><p>Use the six-digit code issued for your election.</p></article>
            <article><h2>Choose your candidates</h2><p>Pick up to the limit for each position.</p></article>
            <article><h2>Review and submit</h2><p>Check your choices before casting your ballot.</p></article>
          </section>
          """ : "")}
        </main>
        """,admin || needsSetup ? "" : PublicAdminLink());
}

string VotingCodeTicket() => """
    <div class='voting-code-ticket' aria-hidden='true'>
      <div><span class='public-check'>✓</span><strong>Voting code</strong></div>
      <span class='code-ticket-digits'>••••••</span>
    </div>
    """;

string PublicAdminLink() => "<a class='public-nav-link' href='/login?role=admin'>Administrator sign-in</a>";

ElectionTurnout TryTurnout(){try{return store.GetTurnout(CurrentElection().ElectionId);}catch{return new ElectionTurnout(CurrentElection().Voters.Count(v=>v.Status=="Active"),CurrentElection().Voters.Count(v=>v.Voted));}}
string LoginPage(string role,string error="",bool passwordChanged=false)
{
    var isAdmin=role=="admin";
    var fields=isAdmin
        ? "<label>Administrator ID<input name='id' required autocomplete='username'></label><label>Password<input name='password' required type='password' autocomplete='current-password'></label>"
        : "<label>Voting code<input name='code' required inputmode='numeric' pattern='[0-9]{6}' maxlength='6' autocomplete='off' aria-describedby='voting-code-help'></label>";
    var heading=isAdmin ? "Administrator sign-in" : "Open your ballot";
    var help=isAdmin ? "Use your administrator credentials." : "Your six-digit voting code finds your election.";
    var notice=passwordChanged
        ? "<p class='password-success' role='status'>Password updated. Sign in with your new password.</p>"
        : Alert(error);
    var visual=isAdmin ? """
        <div class='public-login-visual public-login-admin'>
          <span class='public-label'>Admin access</span>
          <p class='public-display'>Election<br><em>workspace</em></p>
          <ul class='admin-access-list'>
            <li>Election details</li><li>Voting codes</li><li>Results</li>
          </ul>
        </div>
        """ : $"""
        <div class='public-login-visual public-login-student'>
          <span class='public-label'>Student voting</span>
          <p class='public-display'>Your ballot<br>starts here.</p>
          {VotingCodeTicket()}
        </div>
        """;
    return Layout(isAdmin?"Sign in":"Student sign in",$"""
        <main class='election-public public-login'>
          <a class='public-back' href='/'>← Back to home</a>
          <section class='public-login-card' aria-labelledby='public-login-title'>
            {visual}
            <div class='public-login-pane'>
              <h1 id='public-login-title'>{heading}</h1>
              <p id='voting-code-help'>{help}</p>
              {notice}
              <form method='post' action='/login' class='public-login-form'>
                <input type='hidden' name='role' value='{E(role)}'>
                {fields}
                <button class='public-button' type='submit'>{(isAdmin?"Sign in":"Open ballot")}</button>
              </form>
              {(isAdmin ? "" : "<p class='public-login-footnote'>Need a code? Contact your election administrator.</p>")}
            </div>
          </section>
        </main>
        """,isAdmin ? "<a class='public-nav-link' href='/login?role=student'>Student voting</a>" : PublicAdminLink());
}
string SetupPage(string error="")=>Layout("First time setup",$"<section class='auth-card'><a class='back' href='/'>← Home</a><span class='eyebrow'>FIRST TIME SETUP</span><h1>Start with your admin account.</h1><p>Create the first administrator account for this election database.</p>{Alert(error)}<form method='post' class='form'><label>ADMINISTRATOR ID<input name='id' required minlength='3'></label><label>PASSWORD <small>At least 12 characters</small><input name='password' required type='password' minlength='12'></label><button class='button button-dark'>Create account <span>↗</span></button></form></section>","");
string Alert(string text)=>string.IsNullOrWhiteSpace(text)?"":$"<div class='alert'>{E(text)}</div>";

string AdminNotice(string message, string popupTitle) => popupTitle.Length==0 ? Alert(message) :
    Alert(message) + $"<dialog class='voting-code-popup' aria-labelledby='voting-code-popup-title'>" +
    $"<h2 id='voting-code-popup-title'>{E(popupTitle)}</h2><p>{E(message)}</p>" +
    "<form method='dialog'><button class='button button-dark' autofocus>OK</button></form></dialog>";
string Ballot(HttpContext c,string error="")
{
    var unavailable=StudentVotingUnavailableMessage(CurrentElection());
    if(unavailable.Length>0) return LoginPage("student",unavailable);
    var id=c.Session.GetString("user")??""; var voter=FindVoter(id);
    if(voter==null) return Layout("Ballot",$"<section class='auth-card'><h1>Voter record not found</h1><p>Please contact an election administrator.</p>{Alert(error)}</section>","");
    if(voter.Voted) return Layout("Ballot",$"<section class='auth-card'><span class='eyebrow'>BALLOT RECEIVED</span><h1>You have already voted.</h1><p>Thank you for participating in {E(CurrentElection().Election.Term)}.</p></section>","");
    var byPosition=BallotCandidatesByPosition();
    var positions=VisiblePositions(CurrentElection().ElectionId, voter).Where(position=>byPosition.Contains(position.Id)).ToList();
    if (positions.Count == 0)
        return Layout("Ballot","<section class='auth-card'><h1>No ballot available</h1><p>There are no candidates for your voting group or program. Please contact an election administrator.</p><a class='back' href='/logout'>Sign out</a></section>","");
    var programs=CandidatePrograms(CurrentElection().Voters);
    var positionLinks=string.Concat(positions.Select((p,index)=>
        $"<li><button type='button' data-ballot-step='{index}' aria-controls='ballot-step-{index}'><span>{E(BallotPositionTitle(p))}</span><span data-ballot-answered></span></button></li>"));
    var blocks=string.Join("",positions.Select((p,index)=>
    {
        var limit=BallotSelectionLimit(p);
        var inputType=limit>1?"checkbox":"radio";
        var limitAttribute=limit>1?$" data-max-selections='{limit}'":"";
        var limitNote=limit>1?$"<p class='selection-limit' aria-live='polite'>Choose up to {limit} candidates.</p>":"";
        var candidates=string.Join("",byPosition[p.Id].Select(x=>
        {
            var program=programs.TryGetValue(RosterNameKey(x.Name),out var value)
                ? $"<small class='candidate-program'>{E(value)}</small>" : "";
            return $"<label class='choice'><input type='{inputType}' name='p_{E(p.Id)}' value='{E(x.Id)}'>{(string.IsNullOrWhiteSpace(x.Photo)?$"<span class='avatar' aria-hidden='true'>{E(Initials(x.Name))}</span>":$"<img class='candidate-photo' src='{E(x.Photo)}' referrerpolicy='no-referrer' alt='' loading='lazy'>")}<span class='candidate-detail'><strong>{E(x.Name)}</strong>{program}{CandidateGroupText(x)}</span><span class='ballot-choice-indicator' aria-hidden='true'></span></label>";
        }));
        return $"<article class='position-card' id='ballot-step-{index}' aria-labelledby='ballot-position-{index}'><div class='position-head'><div><h2 id='ballot-position-{index}' tabindex='-1'>{E(BallotPositionTitle(p))}</h2><p>{E(p.Description)}</p></div>{(limit==1?"<span class='ballot-position-limit'>Choose one</span>":"")}</div><div class='candidate-choices'{limitAttribute}>{limitNote}{candidates}</div><button class='ballot-clear' type='button' data-ballot-clear hidden>Clear selection</button></article>";
    }));
    return Layout("Your ballot",$"""
        <main class='election-public guided-ballot'>
          <header class='guided-ballot-header'>
            <div><span class='public-label'>{E(CurrentElectionGroup())} · {E(CurrentElection().Election.Term)}</span>
              <h1>{E(CurrentElection().Election.Type)}</h1>
              <p>Choose up to the limit shown. You can leave any position blank.</p>
            </div>
            <div class='ballot-progress' data-ballot-progress hidden>
              <span id='ballot-progress-label' aria-live='polite'>0 of {positions.Count} positions answered</span>
              <progress max='{positions.Count}' value='0' aria-labelledby='ballot-progress-label'></progress>
            </div>
          </header>
          {Alert(error)}
          <form action='/ballot' method='post' class='ballot-form'>
            <nav class='ballot-step-nav' aria-label='Ballot positions' data-ballot-navigation hidden>
              <h2>Positions</h2><ol>{positionLinks}</ol>
            </nav>
            <div class='ballot-main'>
              <div class='ballot-list'>{blocks}</div>
              <div class='ballot-actions'>
                <button type='button' class='public-button ballot-secondary' data-ballot-previous hidden>Previous</button>
                <button type='button' class='public-button ballot-secondary' data-ballot-next hidden>Next position</button>
                <button type='submit' class='public-button' data-ballot-review onclick="return confirm('Submit your ballot? You cannot change it after submission.')">Submit ballot</button>
              </div>
            </div>
          </form>
        </main>
        ""","<a class='nav-cta' href='/logout'>Sign out</a>");
}
string Initials(string name)=>string.Join("",name.Split(' ',StringSplitOptions.RemoveEmptyEntries).Take(2).Select(x=>char.ToUpperInvariant(x[0])));

string Admin(HttpContext c,string page,string error="",string popupTitle="",bool rosterSaved=false)
{
    page=page.ToLowerInvariant();
    var active=page=="new-election"?"settings":page;
    var nav=new[]{("dashboard","Overview"),("candidates","Candidates"),("voters","Voters"),("archive","Archive"),("settings","Elections"),("account-settings","Settings")};
    if (page=="archive")
    {
        try { CurrentElection().Archive=store.ReadArchives(); }
        catch (Microsoft.Data.SqlClient.SqlException ex)
        {
            app.Logger.LogWarning("Archive refresh failed (SQL error {Number}).",ex.Number);
            error += " The archive could not refresh from SQL Server. Reload the page to try again.";
        }
        var selectedArchive=c.Request.Query["archiveId"].ToString();
        if (selectedArchive.Length is > 0 and <= 50 &&
            CurrentElection().Archive.FirstOrDefault(item=>item.Id==selectedArchive) is { } archive)
        {
            try { archive.Results=store.ReadArchivedResults(archive.Id); }
            catch (Microsoft.Data.SqlClient.SqlException ex)
            {
                app.Logger.LogWarning("Archive results could not load (SQL error {Number}).",ex.Number);
                error += " The selected results could not load. Try again.";
            }
        }
    }
    var hasElection=CurrentElection().ElectionId!=Guid.Empty;
    var content=page switch
    {
        "archive" => ArchivePage(),
        "settings" => SettingsPage(),
        "account-settings" => AccountSettingsPage(),
        "new-election" => NewElectionPanel(),
        "voters" => VotersPage(),
        "dashboard" when !hasElection => EmptyElectionOverview(),
        "candidates" when !hasElection => EmptyElectionCandidates(),
        _ when !hasElection =>
            "<div class='empty-state'>No elections yet. <a class='text-link' href='/admin/new-election'>Create an election</a>.</div>",
        "candidates" => CandidatesPage(),
        "voting-codes" => VotingCodeDownloadsPage(),
        _ => DashboardPage()+SchoolTurnoutPanel()
    };
    var notice=rosterSaved ? $"<p class='roster-success' role='status'>{E(error)}</p>" : AdminNotice(error,popupTitle);
    var navigation=string.Concat(nav.Select(item=>
        $"<a{(active==item.Item1?" class='selected' aria-current='page'":"")} href='/admin/{item.Item1}'>{item.Item2}</a>"));
    var workspaceHeading=page switch
    {
        "dashboard" => $"<header class='admin-title workspace-heading'><div><h1>Overview</h1><p>Track turnout and results across elections.</p></div>{(hasElection?NewElectionLink():"")}</header>",
        "candidates" => "<header class='admin-title workspace-heading'><div><h1>Candidates</h1><p>Manage parties, positions, and nominations.</p></div></header>",
        _ => ""
    };
    var electionTabs=page is "dashboard" or "candidates" ? ElectionTrackLinks(page) : "";
    var term=CurrentElection().Election.Term;
    return Layout("Admin · "+page,$"""
        <div class='admin-shell option-three-workspace'>
          <aside class='sidebar'>
            <a class='brand' href='/admin'><span class='brand-mark'>STI</span><span>STI Elections<small>Admin workspace</small></span></a>
            <div class='side-caption'>Workspace</div>
            <nav aria-label='Admin workspace'>{navigation}</nav>
            <div class='side-bottom'><div class='account'><span class='account-avatar'>{E(Initials(c.Session.GetString("user")??"A"))}</span><span>{E(c.Session.GetString("user"))}<small>Administrator</small></span></div><a class='signout' href='/logout'>Sign out</a></div>
          </aside>
          <main class='admin-main'>
            <div class='admin-top'><div><span class='eyebrow'>STI Legazpi{(term.Length>0?$" / School year {E(term)}":"")}</span></div><a class='workspace-public-link' href='/'>View election site ↗</a></div>
            <div class='workspace-page-content'>
              {workspaceHeading}{electionTabs}{notice}{content}
            </div>
          </main>
        </div>
        ""","");
}

string NewElectionLink() => "<a class='button button-dark' href='/admin/new-election'>+ New election</a>";

string EmptyElectionOverview() => $"""
    <section class='panel no-election-intro no-election-overview' aria-labelledby='no-election-overview-title'>
      <div>
        <h2 id='no-election-overview-title'>No elections yet</h2>
        <p>Create a draft to set the voting schedule and build a ballot.</p>
        {NewElectionLink()}
      </div>
      <svg class='no-election-calendar' viewBox='0 0 128 101' width='128' height='101' aria-hidden='true'>
        <rect width='128' height='101' rx='12' fill='#DFE9FF'/>
        <rect x='19' y='20' width='90' height='65' rx='8' fill='#FFFFFF'/>
        <path d='M27 20h74a8 8 0 0 1 8 8v11H19V28a8 8 0 0 1 8-8Z' fill='#1B4CB1'/>
        <rect x='35' y='15' width='6' height='13' rx='3' fill='#0C192C'/>
        <rect x='87' y='15' width='6' height='13' rx='3' fill='#0C192C'/>
        <path d='M38 49h8v8h-8zm20 0h8v8h-8zm20 0h8v8h-8zM38 65h8v8h-8zm20 0h8v8h-8z' fill='#DEE9FB'/>
        <rect x='78' y='65' width='8' height='8' rx='2' fill='#FFCF40'/>
      </svg>
    </section>
    <section class='no-election-next' aria-labelledby='no-election-next-title'>
      <h2 id='no-election-next-title'>What you can do now</h2>
      <div class='no-election-shortcuts'>
        <article class='panel'>
          <h3>Prepare the voter roster</h3>
          <p>Add or import voters and check their program and year level.</p>
          <a class='text-link' href='/admin/voters'>Open Voters →</a>
        </article>
        <article class='panel'>
          <h3>Review past elections</h3>
          <p>Find archived elections and their results when records are available.</p>
          <a class='text-link' href='/admin/archive'>Open Archive →</a>
        </article>
      </div>
    </section>
    """;

string EmptyElectionCandidates() => $"""
    <div class='no-election-candidate-grid'>
      <section class='panel no-election-intro' aria-labelledby='no-election-candidates-title'>
        <h2 id='no-election-candidates-title'>Create an election to add candidates</h2>
        <p>Positions, parties, and nominations belong to an election. A draft lets you set those up before voting opens.</p>
        {NewElectionLink()}
        <footer class='no-election-roster-link'>
          <p>You can prepare the student roster first.</p>
          <a class='text-link' href='/admin/voters'>Open Voters →</a>
        </footer>
      </section>
      <section class='panel no-election-draft-guide' aria-labelledby='no-election-draft-title'>
        <h2 id='no-election-draft-title'>Once the draft is ready</h2>
        <ol class='no-election-steps'>
          <li><h3>Add ballot positions</h3><p>Set who can vote and how many to pick.</p></li>
          <li><h3>Nominate candidates</h3><p>Add candidates under each position.</p></li>
          <li><h3>Assign parties</h3><p>Group candidates where applicable.</p></li>
        </ol>
      </section>
    </div>
    """;

string EmptyElectionSettings() => $"""
    <div class='election-settings-flow'>
      <header class='admin-title settings-page-heading'><div><h1>Elections</h1><p>Set eligibility, voting hours, and access codes.</p></div></header>
      <section class='panel no-election-intro' aria-labelledby='no-election-settings-title'>
        <h2 id='no-election-settings-title'>Start with an election draft</h2>
        <p>Choose an election name, eligible voters, and optional voting dates and times.</p>
        {NewElectionLink()}
      </section>
      <section class='no-election-next' aria-labelledby='no-election-voting-title'>
        <h2 id='no-election-voting-title'>Before you open voting</h2>
        <ol class='panel no-election-steps no-election-voting-steps'>
          <li><h3>Prepare the ballot</h3><p>Add positions and nominees in Candidates.</p></li>
          <li><h3>Check eligible voters</h3><p>Review your roster by program or year level.</p></li>
          <li><h3>Generate voting codes</h3><p>Issue codes after the roster and ballot are ready.</p></li>
        </ol>
      </section>
    </div>
    """;

string ArchiveUndoForm() => !CurrentElection().Open && !CurrentElection().HasOpened &&
    CurrentElection().Archive.LastOrDefault(archive=>archive.ElectionSeriesId==CurrentElection().ElectionSeriesId) is { Published:false }
    ? """
        <form method='post' action='/admin/action' class='archive-undo-form' onsubmit="return confirm('Restore the previous election? The current draft will no longer be active.')">
          <input type='hidden' name='action' value='undo-archive'>
          <button class='button button-outline' type='submit'>Undo latest archive</button>
        </form>
        """
    : "";

string ResultBadge(int votes, int max, int tied, string label) =>
    votes == max && max > 0 ? $" <b class='winner'>{(tied > 1 ? "TIED" : label)}</b>" : "";

string SchoolTurnoutPanel()
{
    var totals = RoundNeedsName() ? [] : store.GetSchoolTurnout(CurrentElection().ElectionId, false);
    var audience = CurrentElection().Election.VoterAudience;
    var groups = new[] { "JHS","SHS","COLLEGE" }
        .Where(group => Logic.IsShsStrandAudience(audience) ? group=="SHS" :
            Logic.CollegeProgramAudiences.ContainsKey(audience) ? group=="COLLEGE" :
            CandidateMatchesAudience(new Voter { VotingDivision=group },audience));
    var rows = string.Join("", groups.Select(group =>
    {
        var row = totals.FirstOrDefault(total => total.Group == group) ?? new SchoolTurnout(group,null,0,0);
        return $"<tr><td>{group}</td><td>{row.Eligible:N0}</td><td>{row.Participated:N0}</td><td>{row.TurnoutPercent:0.0}%</td></tr>";
    }));
    return $"<section class='panel'><h2>Turnout by voting group</h2><div class='table-card'><table><thead><tr><th>GROUP</th><th>ELIGIBLE</th><th>VOTED</th><th>TURNOUT</th></tr></thead><tbody>{rows}</tbody></table></div></section>";
}

string RosterUploadForm() =>
    "<form method='post' action='/admin/action' enctype='multipart/form-data' class='form' data-voter-action>" +
    "<input type='hidden' name='action' value='voter-import'>" +
    AttachmentField("Excel workbooks", "workbooks", ".xls,.xlsx", multiple: true, required: true, showLabel: false) +
    "<p class='form-note'>Include Student ID, Name, and Program or Grade Level. Format IDs as text to keep leading zeros.</p>" +
    "<div class='roster-dialog-actions'><button class='button button-outline' type='button' data-close-roster-dialog>Cancel</button><button class='button button-dark' type='submit'>Import voters</button></div></form>";

string VotingCodeDownloadsPage()
{
    var groups = store.GetVotingCodes(CurrentElection().ElectionId)
        .GroupBy(code => code.Group, StringComparer.OrdinalIgnoreCase)
        .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
        .ToList();
    const string header = "<header class='admin-title'><h1>Unused voting codes</h1><a class='text-link' href='/admin/settings'>Back to settings</a></header>";
    if (groups.Count == 0)
        return header + "<section class='panel'><p>There are no unused voting codes for this election.</p></section>";

    var rows = string.Concat(groups.Select(group =>
        $"<tr><td>{E(group.Key)}</td><td>{group.Count():N0}</td><td><a class='text-link' href='/admin/voting-codes?group={E(Uri.EscapeDataString(group.Key))}'>Download {E(group.Key)} codes</a></td></tr>"));
    return header + $"<div class='table-card'><table><thead><tr><th>Program or grade level</th><th>Unused codes</th><th>Download</th></tr></thead><tbody>{rows}</tbody></table></div>";
}

string VotingCodeForms()
{
    var electionId = CurrentElection().ElectionId;
    var generated = store.HasGeneratedVotingCodes(electionId);
    var action=generated
        ? "<a class='button button-outline' href='/admin/voting-codes'>Download unused codes</a>"
        : $"<form method='post' action='/admin/action'><input type='hidden' name='action' value='codes-generate'><input type='hidden' name='electionId' value='{electionId}'><button class='button button-dark'>Generate codes</button></form>";
    return "<div class='settings-code-heading'><h2>Voting codes</h2>" + (generated?"<span class='status-pill'>Generated</span>":"") + "</div>" + action +
        "<form method='post' action='/admin/action' class='form settings-code-reissue'><input type='hidden' name='action' value='code-reissue'>" +
        "<label>Student ID<input name='id' maxlength='50' placeholder='Enter a student ID' required></label><div><button class='button button-outline'>Reissue code</button></div></form>";
}

string ArchiveReportActions(ArchivedElection archive)
{
    var id = E(Uri.EscapeDataString(archive.Id));
    var resultsLink=$"<a class='text-link' href='/admin/archive?archiveId={id}#{id}'>View archived results</a>";
    return resultsLink + (archive.Published
        ? $"<a class='text-link' href='/results/{id}'>View published results</a><a class='text-link' href='/admin/results/{id}/export'>Export CSV</a>"
        : $"<form method='post' action='/admin/action'><input type='hidden' name='action' value='publish-results'><input type='hidden' name='id' value='{E(archive.Id)}'><button class='button button-small' type='submit'>Publish results</button></form>");
}

bool RoundNeedsName() => CurrentElection().Election.Type == Logic.UnnamedRoundType(CurrentElection().ElectionId);

string DashboardPage()
{
    var needsName=RoundNeedsName();
    var electionHeading=needsName ? "<h1>Election overview</h1>" : $"<h1>{E(CurrentElection().Election.Type)}</h1>";
    var t=needsName ? new ElectionTurnout(0,0) : TryTurnout();
    var pct=t.Eligible==0?0:Math.Round(t.Participated*100.0/t.Eligible,1); List<ElectionResultRecord> rows; try{rows=store.GetResults(CurrentElection().ElectionId);}catch{rows=new();}
    var byPosition = rows.Where(row => row.CandidateId is not null)
        .ToLookup(row => row.PositionId, StringComparer.OrdinalIgnoreCase);
    var positions = new StringBuilder();
    foreach (var position in OrderedPositions(CurrentElection().Positions))
    {
        if (!byPosition.Contains(position.Id)) continue;
        var candidates = byPosition[position.Id].OrderByDescending(row => row.Votes).ToList();
        var highest = candidates[0].Votes;
        var tied = candidates.Count(row => row.Votes == highest);
        var lines = string.Join("", candidates.Select(row =>
        {
            var width = highest == 0 ? 0 : row.Votes * 100 / highest;
            return $"<div class='result-line'><span>{E(row.CandidateName)}{ResultBadge(row.Votes,highest,tied,"LEADING")}</span><span>{row.Votes}</span><div class='meter'><i style='width:{width}%'></i></div></div>";
        }));
        positions.Append($"<div class='result-card'><div class='result-title'><div><span class='eyebrow'>{E(position.Program==""?"GENERAL":position.Program.ToUpperInvariant())}</span><h3>{E(position.Title)}</h3></div><span>{candidates.Sum(row=>row.Votes)} votes</span></div>{lines}</div>");
    }
    var election=CurrentElection().Election;
    var phase=Phase();
    return $"""
        <section class='workspace-overview' aria-labelledby='overview-election-name'>
          <header class='workspace-section-heading'>
            <h2 id='overview-election-name'>{E(needsName?"Untitled election":election.Type)}</h2>
            <a class='text-link' href='/admin/settings'>Manage election</a>
          </header>
          <div class='stats'>
            <article><span>Eligible voters</span><strong>{t.Eligible:N0}</strong></article>
            <article><span>Ballots cast</span><strong>{t.Participated:N0}</strong></article>
            <article><span>Turnout</span><strong>{pct:0.0}%</strong><div class='mini-meter'><i style='width:{pct.ToString(CultureInfo.InvariantCulture)}%'></i></div></article>
            <article><span>Candidates</span><strong>{CurrentElection().Candidates.Count}</strong></article>
          </div>
          <div class='workspace-results-grid'>
            <section class='panel workspace-results' aria-labelledby='workspace-results-title'>
              <header class='workspace-section-heading'><h2 id='workspace-results-title'>Current results</h2><a class='text-link' href='/admin/archive'>View archive</a></header>
              {(positions.Length==0?"<p class='workspace-empty'>Results will appear when candidates are added.</p>":$"<div class='results-grid'>{positions}</div>")}
            </section>
            <aside class='panel workspace-schedule' aria-labelledby='workspace-schedule-title'>
              <h2 id='workspace-schedule-title'>Voting schedule</h2>
              <span class='workspace-phase{(phase=="Open"?" workspace-phase-open":"")}'>{phase}</span>
              <dl><dt>Starts</dt><dd>{E(OverviewScheduleDate(election.Start,election.StartTime))}</dd><dt>Ends</dt><dd>{E(OverviewScheduleDate(election.End,election.EndTime))}</dd></dl>
              <a class='text-link' href='/admin/settings'>Manage schedule</a>
            </aside>
          </div>
        </section>
        """;
}

string OverviewScheduleDate(string date,string time)
{
    if (!DateOnly.TryParseExact(date,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var day))
        return "Not scheduled";
    var label=day.ToString("d MMM yyyy",CultureInfo.InvariantCulture);
    return TimeOnly.TryParseExact(time,"HH:mm",CultureInfo.InvariantCulture,DateTimeStyles.None,out var clock)
        ? label + ", " + clock.ToString("h:mm tt",CultureInfo.InvariantCulture)
        : label;
}

string CandidatePartyToolbar(IReadOnlyList<string> parties)
{
    var byParty=CurrentElection().Candidates.ToLookup(candidate=>candidate.GroupDescription,StringComparer.OrdinalIgnoreCase);
    var tags=string.Concat(parties.Select(name=>
        $"<li><span>{E(name)}</span> <span class='party-candidate-count' data-party='{E(name)}'>{byParty[name].Count()}</span>" +
        $"<form method='post' action='/admin/action' onsubmit=\"return confirm('Remove this party? Its candidates will become Independent.')\"><input type='hidden' name='action' value='candidate-party-remove'><input type='hidden' name='partyName' value='{E(name)}'><button class='party-remove' type='submit' aria-label='Remove party {E(name)}' title='Remove party'>×</button></form></li>"));
    return $"""
        <section class='panel candidate-party-toolbar' id='parties' aria-labelledby='candidate-party-title'>
          <div class='candidate-party-header'>
            <h2 id='candidate-party-title'>Parties</h2>
            {(parties.Count==0?"":$"<ul aria-label='Parties and candidate counts'>{tags}</ul>")}
          </div>
          <details class='candidate-add-party'>
            <summary class='button button-outline'>+ Add party</summary>
            <form class='form' method='post' action='/admin/action'>
              <input type='hidden' name='action' value='candidate-party-add'>
              <label>Party name<input name='partyName' maxlength='100' required></label>
              <button class='button button-dark' type='submit'>Save party</button>
            </form>
          </details>
        </section>
        """;
}

string CandidateNominationPanel(IEnumerable<Voter> roster)
{
    return $"<section class='candidate-nomination' id='candidate-nomination'><h2>Nominate a candidate</h2><button class='button button-outline' type='button' data-return-to-position-editor hidden>Back to position editor</button><form class='form' method='post' action='/admin/action' enctype='multipart/form-data'><input type='hidden' name='action' value='candidate-add'>{CandidateNameField(roster)}{CandidatePositionFields()}<label>Ballot number<input type='number' min='0' name='number' value='0'></label>{CandidatePhotoFields()}<div class='candidate-form-footer'><button class='button button-dark'>Add candidate</button><p class='form-note'>Photo optional. JPG, PNG, or WebP up to 5 MB.</p></div></form></section>";
}

string PositionScopeLabel(string scope) => scope switch
{
    "" or "COLLEGE" => "Tertiary",
    "ALL" => "High School and Tertiary",
    "SCHOOL" => "High School",
    _ when scope.StartsWith("GRADE ",StringComparison.Ordinal) => "Grade "+scope[6..],
    _ => scope
};

string BallotPositionList()
{
    var election=CurrentElection();
    var candidates=BallotCandidatesByPosition();
    var positions=OrderedPositions(election.Positions.Where(position=>position.ShowInWorkspace || candidates.Contains(position.Id)));
    var rows=string.Concat(positions.Select(position =>
    {
        var count=candidates[position.Id].Count();
        var title=E(position.Title);
        var badge=$"{count} {(count==1?"candidate":"candidates")}";
        return $"""
            <li class='ballot-position-row' data-ballot-position='{title}'>
              <div><strong>{title}</strong><small>{E(PositionScopeLabel(position.Program))}{(position.YearLevel is int year && position.Program!=$"GRADE {year}"?$" · {YearLevelLabel(year)}":"")} · Pick {BallotSelectionLimit(position)}</small></div>
              <span class='ballot-position-badge'>{badge}</span>
              <div class='ballot-position-controls'>
                <button class='button button-outline' type='button' data-edit-ballot-position='{title}' aria-label='Edit {title}'>Edit</button>
                <button class='button button-dark ballot-position-nominate' type='button' data-nominate-position='{title}' aria-label='Add candidate for {title}'{(IsPositionAllowed(position.Title,position.Program,position.YearLevel)?"":" disabled")}>+ Add candidate</button>
              </div>
            </li>
            """;
    }));
    return $"""
        <section class='panel ballot-position-list' aria-labelledby='ballot-positions-heading'>
          <header class='ballot-position-list-header'>
            <div><h2 id='ballot-positions-heading'>Ballot positions</h2><p>{positions.Count} {(positions.Count==1?"position":"positions")} · {election.Candidates.Count} {(election.Candidates.Count==1?"candidate":"candidates")}</p></div>
          </header>
          {(positions.Count==0?"<p class='ballot-position-empty'>Add or save a position in the editor to show it here.</p>":$"<ul>{rows}</ul>")}
        </section>
        """;
}

string CandidatesPage()
{
    var roster=store.ReadVoters(CurrentElection().ElectionId);
    var parties=store.ReadElectionParties(CurrentElection().ElectionId);
    var programs=CandidatePrograms(roster);
    var rows=string.Concat(CurrentElection().Candidates.Select(candidate =>
    {
        var position=CurrentElection().Positions.FirstOrDefault(item=>item.Id==candidate.Pos)?.Title ?? "";
        var votes=CurrentElection().Votes.Count(vote=>vote.Cand==candidate.Id);
        var hasPhoto=!string.IsNullOrWhiteSpace(candidate.Photo);
        var image=hasPhoto
            ? $"<img class='candidate-photo' src='{E(candidate.Photo)}' referrerpolicy='no-referrer' alt='' loading='lazy'>"
            : $"<span class='avatar' aria-hidden='true'>{E(Initials(candidate.Name))}</span>";
        var photoLabel=hasPhoto ? "Change candidate photo" : "Add candidate photo";
        var photo=$"<form method='post' action='/admin/action' enctype='multipart/form-data'>" +
            $"<input type='hidden' name='action' value='candidate-photo'><input type='hidden' name='id' value='{E(candidate.Id)}'>" +
            $"<label class='candidate-photo-picker' title='{photoLabel}'>{image}<span class='candidate-photo-add' aria-hidden='true'>+</span>" +
            $"<input type='file' name='photo' accept='image/jpeg,image/png,image/webp' aria-label='{photoLabel} for {E(candidate.Name)}' required></label>" +
            "<noscript><button class='link-action'>Save photo</button></noscript></form>";
        var removePhoto=hasPhoto
            ? $"<form method='post' action='/admin/action'><input type='hidden' name='action' value='candidate-photo-remove'><input type='hidden' name='id' value='{E(candidate.Id)}'><button class='link-danger'>Remove photo</button></form>"
            : "";
        var removeCandidate=$"<form method='post' action='/admin/action'><input type='hidden' name='action' value='candidate-delete'><input type='hidden' name='id' value='{E(candidate.Id)}'><button class='link-danger' type='submit'>Remove candidate</button></form>";
        return $"<tr data-position='{E(position)}'><td>{E(CandidateNameText(candidate.Name))}</td>" +
            $"<td>{E(programs.GetValueOrDefault(RosterNameKey(candidate.Name),"—"))}</td><td>{votes}</td><td>{photo}{removePhoto}</td><td>{CandidatePartyField(candidate,parties)}</td><td>{removeCandidate}</td></tr>";
    }));
    return $"""
        <header class='admin-title candidate-workspace-heading'>
          <div><h2>{E(RoundNeedsName()?"Untitled election":CurrentElection().Election.Type)} <span class='status-pill'>{E(Phase())}</span></h2><p>{E(CurrentElection().Election.Term)}</p></div>
          <div class='ballot-position-controls'>
            <button class='button button-outline' type='button' data-toggle-candidate-editor aria-controls='candidate-workspace-sidebar' aria-expanded='true' hidden>Hide position editor</button>
          </div>
        </header>
        {CandidatePartyToolbar(parties)}
        <div class='candidate-workspace'>
          <div class='candidate-workspace-main'>
            {BallotPositionList()}
            <div class='table-card candidate-source-table'{(CurrentElection().Candidates.Count==0?" hidden":"")}><table><thead><tr><th>NAME</th><th>PROGRAM</th><th>VOTES</th><th>CANDIDATE PHOTO</th><th>PARTY</th><th>ACTIONS</th></tr></thead><tbody>{rows}</tbody></table></div>
          </div>
          <aside class='panel candidate-workspace-sidebar' id='candidate-workspace-sidebar' aria-label='Ballot editing'>
            {CandidateNominationPanel(roster)}
            {PositionManagementPanel()}
          </aside>
        </div>
        """;
}
string RosterProgram(Voter voter) => voter.VotingDivision switch
{
    "COLLEGE" => voter.VotingProgramCode ?? "Tertiary",
    "JHS" => "Junior High School",
    "SHS" when Logic.IsShsStrandAudience($"SHS:{voter.VotingProgramCode}") => voter.VotingProgramCode!,
    "SHS" => "Senior High School",
    _ => "Unassigned"
};

int? RosterYear(Voter voter) => voter.VotingDivision=="COLLEGE" ? voter.CollegeYearLevel : voter.GradeLevel;

string VotersPage()
{
    var election=CurrentElection();
    var hasElection=election.ElectionId!=Guid.Empty;
    var voters=store.ReadVoters(election.ElectionId);
    var editable=!activeElections.Values.Any(item=>item.Open);
    var disabled=editable ? "" : " disabled";
    var programs=voters.GroupBy(RosterProgram,StringComparer.OrdinalIgnoreCase)
        .OrderBy(group=>group.Key,StringComparer.OrdinalIgnoreCase).ToArray();
    var programOptions=string.Concat(programs.Select(group=>$"<option value='{E(group.Key)}'>{E(group.Key)}</option>"));
    var yearOptions=string.Concat(voters.Select(RosterYear).Distinct().OrderBy(year=>year ?? int.MaxValue)
        .Select(year=>$"<option value='{year?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}'>{(year is int level ? YearLevelLabel(level) : "Unassigned year")}</option>"));
    var columns=(editable ? 2 : 0)+(hasElection ? 1 : 0)+4;
    var tables=string.Concat(programs.Select(program=>
    {
        var groups=string.Concat(program.GroupBy(RosterYear).OrderByDescending(group=>group.Key ?? 0).Select(group=>
        {
            var key=group.Key?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
            var year=group.Key is int level ? YearLevelLabel(level) : "Unassigned year";
            var rows=string.Concat(group.OrderBy(voter=>voter.Name,StringComparer.OrdinalIgnoreCase).Select(voter=>
            {
                var name=CandidateStudentName(voter);
                var active=voter.Status=="Active";
                var selection=editable
                    ? $"<td><input type='checkbox' data-roster-select value='{E(voter.Id)}' aria-label='Select {E(name)}'{(active?"":" disabled")}></td>" : "";
                var participation=hasElection
                    ? $"<td>{(voter.Voted?"<span class='voted'>Voted</span>":"Not yet")}</td>" : "";
                var remove=editable && active
                    ? $"<form method='post' action='/admin/action' data-voter-action onsubmit=\"return confirm('Remove this student from the active voter roster?')\"><input type='hidden' name='action' value='voter-graduate'><input type='hidden' name='studentId' value='{E(voter.Id)}'><button class='link-danger' type='submit'>Remove voter</button></form>" : "";
                var review=voter.VotingDivision is null && active ? " <small>Needs division review</small>" : "";
                return $"<tr data-roster-row>{selection}<th scope='row' data-student-name>{E(name)}</th><td>{E(voter.Id)}</td>" +
                    $"<td>{E(voter.Section)}{review}</td><td><span class='table-status{(active?"":" roster-inactive")}'>{E(voter.Status)}</span></td>" +
                    participation+(editable ? $"<td>{remove}</td>" : "")+"</tr>";
            }));
            return $"<tbody data-roster-year='{key}' data-year-label='{E(year)}'><tr class='roster-year-header'><th scope='rowgroup' colspan='{columns}'>" +
                $"<button type='button' data-toggle-roster-year aria-expanded='true'><span aria-hidden='true'>⌄</span>{E(year)}<span class='roster-year-count' data-roster-year-count>{group.Count():N0} voters</span></button></th></tr>{rows}</tbody>";
        }));
        return $"""
            <section class='table-card roster-program' data-roster-program='{E(program.Key)}'>
              <header class='roster-program-heading'><h2>{E(program.Key)}</h2><p data-roster-program-count>{program.Count():N0} voters</p></header>
              <table aria-label='{E(program.Key)} voters'><thead><tr>
                {(editable?"<th scope='col'><input type='checkbox' aria-label='Select visible voters in this program' data-roster-select-all></th>":"")}
                <th scope='col'>Student</th><th scope='col'>Student ID</th><th scope='col'>Section</th><th scope='col'>Status</th>
                {(hasElection?"<th scope='col'>Participation</th>":"")}{(editable?"<th scope='col'>Actions</th>":"")}
              </tr></thead>{groups}</table>
            </section>
            """;
    }));
    return $"""
        <section class='roster-workspace'>
          <header class='admin-title roster-title'>
            <div><h1>Voters</h1><p>Manage the student roster by program and year level.</p></div>
            <div class='roster-heading-actions'>
              <button type='button' class='button button-outline' data-open-roster-dialog='roster-import'{disabled}>Import Excel</button>
              <button type='button' class='button button-dark' data-open-roster-dialog='roster-add'{disabled}>+ Add voter</button>
            </div>
          </header>
          {(!editable?"<p class='roster-notice'>Close voting in all elections to update the shared roster.</p>":"")}
          <section class='panel roster-filters' aria-label='Find voters'>
            <form class='roster-filter-form' role='search'>
              <label>Program<select name='program'><option value=''>All programs</option>{programOptions}</select></label>
              <label>Year level<select name='year'><option value=''>All year levels</option>{yearOptions}</select></label>
              <label>Search students<input type='search' name='query' placeholder='Name or student ID' maxlength='200' autocomplete='off'></label>
              {(editable?"<button type='button' class='button button-outline' data-roster-select-year>Select Year 4</button>":"")}
              <button type='reset' class='roster-link'>Clear filters</button>
            </form>
            <p class='roster-count' data-roster-count role='status'>{voters.Count:N0} voters</p>
          </section>
          <div class='roster-selection' data-roster-selection hidden>
            <div><strong data-roster-selected-count></strong><p data-roster-selected-cohorts></p></div>
            <div class='roster-heading-actions'>
              <button type='button' class='roster-link' data-roster-clear-selection>Clear selection</button>
              <button type='button' class='button roster-danger' data-open-roster-dialog='roster-graduate'>Mark as graduated</button>
            </div>
          </div>
          {tables}
          <p class='panel empty-state' data-roster-empty{(voters.Count==0?"":" hidden")}>No voters match your filters.</p>
          <dialog class='roster-dialog' id='roster-add' aria-labelledby='roster-add-title'>
            <h2 id='roster-add-title'>Add voter</h2>
            <form method='post' action='/admin/action' class='form' data-voter-action>
              <input type='hidden' name='action' value='voter-add'>
              <div class='roster-add-fields'>
                <label>Student ID<input name='id' maxlength='50' required autofocus></label>
                <label>Program &amp; year<input name='section' placeholder='BSIT 4Y1' maxlength='80' required></label>
                <label>First name<input name='first' maxlength='100' required></label>
                <label>Last name<input name='last' maxlength='100' required></label>
                <label>Middle name<input name='middle' maxlength='100'></label>
                <label>Suffix<input name='suffix' placeholder='Jr., III' maxlength='20'></label>
              </div>
              <div class='roster-dialog-actions'><button class='button button-outline' type='button' data-close-roster-dialog>Cancel</button><button class='button button-dark' type='submit'{disabled}>Add voter</button></div>
            </form>
          </dialog>
          <dialog class='roster-dialog' id='roster-import' aria-labelledby='roster-import-title'>
            <h2 id='roster-import-title'>Import voters from Excel</h2>
            {RosterUploadForm()}
          </dialog>
          <dialog class='roster-dialog' id='roster-graduate' aria-labelledby='roster-graduate-title'>
            <h2 id='roster-graduate-title'>Mark selected students as graduated?</h2>
            <p class='roster-dialog-cohorts' data-roster-confirm-cohorts></p>
            <p>They will leave the active voter roster. Past ballots and election results will remain available.</p>
            <ul class='roster-review' data-roster-review aria-label='Students selected for graduation'></ul>
            <form method='post' action='/admin/action' data-voter-action>
              <input type='hidden' name='action' value='voter-graduate'>
              <input type='hidden' name='selected'>
              <div class='roster-dialog-actions'><button class='button button-outline' type='button' data-close-roster-dialog autofocus>Cancel</button><button class='button roster-danger' type='submit'{disabled}>Confirm graduation</button></div>
            </form>
          </dialog>
        </section>
        """;
}

string ArchivePage()
{
    var archives=CurrentElection().Archive.AsEnumerable().Reverse().ToArray();
    var selected=httpContext.HttpContext?.Request.Query["archiveId"].ToString();
    var groupOptions=string.Concat(archives.Select(a=>ElectionGroupLabel(a.ElectionTrack,a.VoterAudience))
        .Distinct().Order().Select(group=>$"<option>{E(group)}</option>"));
    var termOptions=string.Concat(archives.Select(a=>a.Term).Where(term=>term.Length>0)
        .Distinct().OrderDescending().Select(term=>$"<option>{E(term)}</option>"));
    var rows=string.Concat(archives.Select(archive=>
    {
        var group=ElectionGroupLabel(archive.ElectionTrack,archive.VoterAudience);
        return $"""
            <tr data-archive-row data-term='{E(archive.Term)}' data-group='{E(group)}'>
              <th scope='row'>{E(archive.Type)}</th><td>{E(group)}</td><td>{E(archive.Term)}</td>
              <td><span class='workspace-phase{(archive.Published?" workspace-phase-open":"")}'>{(archive.Published?"Published":"Unpublished")}</span></td>
              <td class='archive-actions'>{ArchiveReportActions(archive)}</td>
            </tr>
            """;
    }));
    var detail=archives.FirstOrDefault(a=>a.Id==selected);
    return $"""
        <header class='admin-title workspace-heading'><div><h1>Archive</h1><p>Review completed elections and manage published results.</p></div></header>
        {ArchiveUndoForm()}
        <section class='panel workspace-archive' aria-labelledby='archive-list-title' data-archive-list>
          <h2 id='archive-list-title'>Archived elections</h2>
          {(archives.Length==0?"<p class='workspace-empty'>No elections have been archived yet.</p>":$"""
            <div class='archive-filters' data-archive-filters hidden>
              <label>School year<select name='archive-term'><option value=''>All years</option>{termOptions}</select></label>
              <label>Election group<select name='archive-group'><option value=''>All election groups</option>{groupOptions}</select></label>
            </div>
            <div class='table-card'><table>
              <thead><tr><th scope='col'>Election</th><th scope='col'>Group</th><th scope='col'>School year</th><th scope='col'>Results</th><th scope='col'>Actions</th></tr></thead>
              <tbody>{rows}</tbody>
            </table></div>
            <p class='workspace-empty' data-archive-empty role='status' hidden>No archived elections match these filters.</p>
            """)}
        </section>
        {(detail is null?"":ArchiveResultsDetail(detail))}
        """;
}

string ArchiveResultsDetail(ArchivedElection archive)
{
    var positions=string.Concat(PositionsWithCandidates(archive.Results).Select(position=>
    {
        var max=position.Candidates.Max(candidate=>candidate.Votes);
        var tied=position.Candidates.Count(candidate=>candidate.Votes==max);
        var lines=string.Concat(position.Candidates.OrderByDescending(candidate=>candidate.Votes).Select(candidate=>
            $"<div class='result-line'><span>{E(candidate.Name)}{ResultBadge(candidate.Votes,max,tied,"TOP COUNT")}</span><span>{candidate.Votes}</span></div>"));
        return $"<div class='result-card'><div class='result-title'><h3>{E(position.Position)}</h3><span>{E(position.Program)}</span></div>{lines}</div>";
    }));
    return $"""
        <section class='archive-card' id='{E(Uri.EscapeDataString(archive.Id))}'>
          <header class='archive-head'><div><h2>{E(archive.Type)} · {E(archive.Term)}</h2><p>Archived {E(archive.ArchivedAt)}</p></div><span>{archive.Voted:N0} / {archive.Eligible:N0} voted</span></header>
          {(positions.Length==0?"<p class='workspace-empty'>No archived candidates for this election.</p>":$"<div class='results-grid'>{positions}</div>")}
        </section>
        """;
}

string AccountSettingsPage() => """
    <div class='election-settings-flow'>
      <header class='admin-title settings-page-heading'><div><h1>Settings</h1><p>Manage access to the administrator account.</p></div></header>
      <div class='account-settings-grid'>
        <section class='panel account-password-card' aria-labelledby='account-password-title'>
          <h2 id='account-password-title'>Change administrator password</h2>
          <form method='post' action='/admin/change-password' class='form'>
            <label>Current password<input type='password' name='currentPassword' autocomplete='current-password' required></label>
            <label>New password<input type='password' name='newPassword' autocomplete='new-password' minlength='12' aria-describedby='password-length' required></label>
            <p id='password-length' class='form-note'>Use at least 12 characters.</p>
            <label>Confirm new password<input type='password' name='confirmPassword' autocomplete='new-password' minlength='12' required></label>
            <div class='settings-form-actions'><button class='button button-dark' type='submit'>Update password</button></div>
          </form>
        </section>
        <aside class='panel account-role-card'><h2>Administrator account</h2><dl><dt>Role</dt><dd>Administrator</dd></dl></aside>
      </div>
    </div>
    """;

string SettingsPage()
{
    var election=CurrentElection();
    if (election.ElectionId==Guid.Empty)
        return EmptyElectionSettings();

    var header=$"<header class='admin-title settings-page-heading'><div><h1>Elections</h1><p>Set eligibility, voting hours, and access codes.</p></div>{NewElectionLink()}</header>";
    var name=RoundNeedsName() ? "Untitled election" : election.Election.Type;
    var phase=Phase();
    var votingHelp=phase switch
    {
        "Open" => "Eligible students can submit ballots.",
        "Coming soon" => "Eligible students can vote when the voting window starts.",
        "Ended" => "The voting window has ended.",
        _ => "Open voting when the ballot and voter list are ready."
    };
    return $"""
        <div class='election-settings-flow' data-settings-election='{election.ElectionSeriesId:D}'>
          {header}
          <section class='panel settings-selected-election'>
            <div><p>Editing election</p><h2>{E(name)}</h2></div>
            <div class='settings-selected-actions'><span class='status-pill'>{E(phase=="Open"?"Voting open":phase)}</span>{SettingsElectionSelector()}</div>
          </section>
          <div class='settings-card-grid'>
            <section class='panel settings-details-card'>
              <h2>Election details</h2>
              <form method='post' action='/admin/action' class='form'>
                <input type='hidden' name='action' value='settings'>
                <label>Election name<input name='type' maxlength='100' value='{E(RoundNeedsName()?"":name)}' required></label>
                <div class='two-fields'><label>School year<input name='term' value='{E(election.Election.Term)}' readonly></label>{AudienceField("audience",election.Election.VoterAudience)}</div>
                <h3>Voting schedule</h3>
                {VotingDateFields(election.Election)}
                <div class='settings-form-actions'><button class='button button-dark'>Save changes</button></div>
              </form>
            </section>
            <div class='settings-side-cards'>
              <section class='panel settings-voting-card'>
                <h2>Voting status</h2>
                <span class='status-pill'>{E(phase)}</span>
                <p>{E(votingHelp)}</p>
                <form method='post' action='/admin/action'>
                  <input type='hidden' name='action' value='voting-status'>
                  <input type='hidden' name='open' value='{(election.Open?"off":"on")}'>
                  <button class='button button-outline'>{(election.Open?"Close voting":"Open voting")}</button>
                </form>
              </section>
              <section class='panel settings-codes-card'>{VotingCodeForms()}</section>
              {DeleteElectionPanel()}
            </div>
          </div>
        </div>
        """;
}

string DeleteElectionPanel()
{
    var election=CurrentElection();
    var control=election.Open
        ? "<button class='button button-outline' type='button' disabled>Delete election</button>"
        : "<form method='post' action='/admin/action' onsubmit=\"return confirm('Permanently delete this election, including its candidates, ballots and voting codes?')\"><input type='hidden' name='action' value='delete-election'><button class='button button-outline' type='submit'>Delete election</button></form>";
    return $"<section class='panel settings-delete-card'><div><h2>Delete election</h2><p>Permanently removes the candidates, ballots, and codes for {E(RoundNeedsName()?"this untitled election":election.Election.Type)}.</p>{(election.Open?"<p>Close voting to enable deletion.</p>":"")}</div>{control}</section>";
}

#pragma warning disable CS8321
void ArchiveCurrent()
{
    store.RefreshVotingData(CurrentElection()); var active=CurrentElection().Voters.Where(v=>v.Status=="Active").ToList(); var rows=store.GetResults(CurrentElection().ElectionId);
    var archive=new ArchivedElection { Id="ARC-"+Guid.NewGuid().ToString("N")[..10], ElectionId=CurrentElection().ElectionId, Type=CurrentElection().Election.Type, Term=CurrentElection().Election.Term, Start=CurrentElection().Election.Start, End=CurrentElection().Election.End, On=CurrentElection().Open, Eligible=active.Count, Voted=active.Count(v=>v.Voted), ArchivedAt=DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), Results=CurrentElection().Positions.Select(p=>new ArchivedResult { Position=p.Title, Program=p.Program, Candidates=rows.Where(r=>r.PositionId==p.Id&&r.CandidateName!=null).Select(r=>new ResultEntry { Name=r.CandidateName!, Votes=r.Votes }).ToList() }).ToList(), Snapshot=CreateSnapshot() };
    CurrentElection().Archive.Add(archive); var positionMap=CurrentElection().Positions.ToDictionary(p=>p.Id,_=>"POS-"+Guid.NewGuid().ToString("N")[..10]); foreach(var p in CurrentElection().Positions)p.Id=positionMap[p.Id]; foreach(var candidate in CurrentElection().Candidates){if(positionMap.TryGetValue(candidate.Pos,out var newPos))candidate.Pos=newPos;candidate.Id="CAND-"+Guid.NewGuid().ToString("N")[..10];} var info=new ElectionInfo { Type=CurrentElection().Election.Type, Term=NextTerm(CurrentElection().Election.Term), Start="", End="" }; CurrentElection().Election=info; CurrentElection().ElectionId=Guid.NewGuid(); CurrentElection().Votes.Clear(); foreach(var v in CurrentElection().Voters)v.Voted=false; CurrentElection().Open=true;
}
string NextTerm(string term){var m=System.Text.RegularExpressions.Regex.Match(term,@"^(\d{4})-(\d{4})$");return m.Success?$"{int.Parse(m.Groups[1].Value)+1}-{int.Parse(m.Groups[2].Value)+1}":term;}
#pragma warning restore CS8321

Snapshot CreateSnapshot() => new()
{
    ElectionId = CurrentElection().ElectionId,
    Candidates = CurrentElection().Candidates.Select(x => new Candidate { Id=x.Id, Pos=x.Pos, Name=x.Name, Av=x.Av, Photo=x.Photo, GroupDescription=x.GroupDescription }).ToList(),
    Voters = CurrentElection().Voters.Select(x => new Voter { Id=x.Id, Name=x.Name, Last=x.Last, First=x.First, Middle=x.Middle, Suffix=x.Suffix, Pin=x.Pin, PinSalt=x.PinSalt?.ToArray(), PinHash=x.PinHash?.ToArray(), Section=x.Section, Status=x.Status, Voted=x.Voted }).ToList(),
    Votes = CurrentElection().Votes.Select(x => new Vote { BallotId=x.BallotId, Voter=x.Voter, Pos=x.Pos, Cand=x.Cand }).ToList(),
    Positions = CurrentElection().Positions.Select(x => new Position { Id=x.Id, Title=x.Title, Description=x.Description, Program=x.Program, MaxSelections=x.MaxSelections, YearLevel=x.YearLevel, ShowInWorkspace=x.ShowInWorkspace }).ToList(),
    Election = new ElectionInfo { Type=CurrentElection().Election.Type, Term=CurrentElection().Election.Term, Start=CurrentElection().Election.Start, End=CurrentElection().Election.End, VoterAudience=CurrentElection().Election.VoterAudience },
    Open = CurrentElection().Open,
    HasOpened = CurrentElection().HasOpened
};

void UndoLatestArchive()
{
    if (CurrentElection().Open || CurrentElection().HasOpened) throw new InvalidOperationException("The latest archive can only be undone before the new election opens.");
    var archives=store.ReadArchives();
    var archive = archives.LastOrDefault(item=>item.ElectionSeriesId==CurrentElection().ElectionSeriesId)
        ?? throw new InvalidOperationException("There is no archived election for this group to undo.");
    var snapshot = store.ReadArchiveSnapshot(archive.Id)
        ?? throw new InvalidOperationException("This archive has no restorable snapshot.");
    if (snapshot.HasOpened is null && archive.Voted > 0)
        throw new InvalidOperationException("This older archive contains votes and needs a database backup to restore safely.");
    var restored = new Db
    {
        ElectionId = snapshot.ElectionId,
        ElectionTrack = CurrentElection().ElectionTrack,
        ElectionSeriesId = CurrentElection().ElectionSeriesId,
        SeriesCreatedAt = CurrentElection().SeriesCreatedAt,
        Candidates = snapshot.Candidates,
        Voters = store.ReadVoters(snapshot.ElectionId),
        Votes = snapshot.Votes,
        Positions = snapshot.Positions,
        Election = snapshot.Election,
        Open = snapshot.Open,
        HasOpened = snapshot.HasOpened ?? snapshot.Open,
        Archive = archives.Where(item => item.Id != archive.Id).ToList()
    };
    store.RestoreArchive(CurrentElection().ElectionId, restored, archive.Id);
    activeElections[restored.ElectionSeriesId] = restored;
    store.RefreshVotingData(restored);
}

string CandidatePhotoFields() =>
    AttachmentField("Candidate photo", "photo", "image/jpeg,image/png,image/webp");

string AttachmentField(string label, string name, string accept, bool multiple = false, bool required = false, bool showLabel = true) =>
    $"<div class='attachment-field'><div class='attachment-list' aria-live='polite'></div><label>{(showLabel ? E(label) : "")}" +
    $"<input type='file' aria-label='{E(label)}' name='{E(name)}' accept='{E(accept)}'{(multiple ? " multiple" : "")}{(required ? " required" : "")}></label></div>";

async Task<string> SaveCandidatePhoto(IFormFile file)
{
    if (file.Length > 5 * 1024 * 1024) throw new InvalidOperationException("Candidate photos must be 5 MB or smaller.");
    var extension = Path.GetExtension(file.FileName).ToLowerInvariant();
    if (extension is not ".jpg" and not ".jpeg" and not ".png" and not ".webp") throw new InvalidOperationException("Candidate photos must be JPG, PNG, or WebP files.");
    var root = app.Environment.WebRootPath ?? Path.Combine(AppContext.BaseDirectory, "wwwroot");
    var directory = Path.Combine(root, "uploads", "candidates");
    Directory.CreateDirectory(directory);
    var fileName = Guid.NewGuid().ToString("N") + extension;
    await using var output = File.Create(Path.Combine(directory, fileName));
    await file.CopyToAsync(output);
    return "/uploads/candidates/" + fileName;
}

void DeleteCandidatePhoto(string? photo)
{
    const string prefix = "/uploads/candidates/";
    if (string.IsNullOrWhiteSpace(photo) || !photo.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return;
    var fileName = Path.GetFileName(photo[prefix.Length..]);
    if (string.IsNullOrWhiteSpace(fileName)) return;
    var root = app.Environment.WebRootPath ?? Path.Combine(AppContext.BaseDirectory, "wwwroot");
    var path = Path.Combine(root, "uploads", "candidates", fileName);
    if (File.Exists(path)) File.Delete(path);
}

string AssetUrl(string name)
{
    var asset = app.Environment.WebRootFileProvider.GetFileInfo(name);
    return $"/{name}?v={asset.LastModified.ToUnixTimeMilliseconds()}";
}

string Layout(string title,string body,string nav)
{
    var securityMetadata = "";
    if (body.Contains("method='post'") || body.Contains("href='/logout'") || nav.Contains("href='/logout'"))
    {
        var tokens = antiforgery.GetAndStoreTokens(httpContext.HttpContext!);
        var field = $"<input type='hidden' name='{E(tokens.FormFieldName)}' value='{E(tokens.RequestToken)}'>";
        body = Regex.Replace(body, "<form\\b[^>]*\\bmethod='post'[^>]*>", match =>
            match.Value + field + (match.Value.Contains("action='/admin/action'",StringComparison.Ordinal)
                ? $"<input type='hidden' name='activeElectionId' value='{CurrentElection().ElectionId:D}'>" : ""));
        securityMetadata = $"<meta name='request-verification-token' content='{E(tokens.RequestToken)}'>";
    }
    var bodyClass = title == "Election" || title == "Welcome" ? "front-page" :
        title == "Sign in" ? "admin-page" :
        title == "Ballot submitted" ? "voter-page ballot-success-page" :
        title == "Student sign in" || title == "Your ballot" || title == "Ballot" ? "voter-page" : "";
    var html=$"<!doctype html><html lang='en'><head><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'><meta name='theme-color' content='#f6f7f4'><title>{E(title)} · STI Elections</title><link rel='stylesheet' href='{AssetUrl("site.css")}'></head><body class='{bodyClass}'><header class='site-nav'><a class='brand' href='/'><span class='brand-mark'>S</span><span>STI ELECTIONS<small>STUDENT VOICE, MOVING FORWARD</small></span></a><div class='nav-right'>{nav}</div></header><div class='page-enter'>{body}</div><footer class='site-footer'><span>STI COLLEGE ELECTIONS</span><span>Every voice moves us forward. <a href='/login?role=admin'>Admin</a></span></footer><script src='{AssetUrl("site.js")}'></script></body></html>";
    var context=httpContext.HttpContext!;
    var pathBase=context.Request.PathBase.Value ?? "";
    securityMetadata += $"<meta name='active-election-id' content='{CurrentElection().ElectionId:D}'><meta name='election-path-base' content='{E(pathBase)}'>";
    html=html.Replace("</head>", securityMetadata + "</head>", StringComparison.Ordinal);
    if (pathBase.Length>0)
        html=Regex.Replace(html, @"(?<attribute>href|action)='(?<path>/[^']*)'", match =>
        {
            var target=match.Groups["path"].Value;
            return IsElectionPath(target) ? $"{match.Groups["attribute"].Value}='{pathBase}{target}'" : match.Value;
        });
    return html;
}
