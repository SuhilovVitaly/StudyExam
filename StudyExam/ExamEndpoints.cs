using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using StudyExam.Data;

record Question(int Section, int Number, int Page, string Topic, string Image, string? Passage,
    string? PassageText, string Stem, string[] Options, int Answer);
record StartRequest(string Mode, int Section, Guid? Retry);
record SaveRequest(int Index, int Choice, string? Essay, int Revision);

static class ExamEndpoints
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void Map(WebApplication app)
    {
        var folder = app.Configuration["StudyExam:MaterialDirectory"] ??
            Path.Combine(AppContext.BaseDirectory, "Material");
        var questions = JsonSerializer.Deserialize<Question[]>(File.ReadAllText(Path.Combine(folder,"questions.json")),Json)!;
        var bank = questions.ToDictionary(q => (q.Section,q.Number));
        var explanations = JsonSerializer.Deserialize<string[][]>(File.ReadAllText(Path.Combine(folder,"explanations.json")))!;
        var essayPromptFile = Path.Combine(folder, "essay.txt");
        var essayPrompt = File.Exists(essayPromptFile) ? File.ReadAllText(essayPromptFile).Trim() : null;
        var media = questions.SelectMany(q => new[] { q.Image, q.Passage }).Append("essay")
            .Where(n => n != null).ToHashSet();
        var api = app.MapGroup("/api").RequireAuthorization();
        api.MapGet("/session", () => Results.NoContent());
        api.MapGet("/image/{name}", (string name) => media.Contains(name)
            ? Results.File(Path.Combine(folder, name + ".png"), "image/png") : Results.NotFound());

        object View(Attempt a)
        {
            var numbers = JsonSerializer.Deserialize<int[]>(a.Numbers)!;
            var answers = JsonSerializer.Deserialize<int[]>(a.Answers)!;
            var items = numbers.Select((n,i) =>
            {
                var q = bank[(a.Section,n)];
                var show = a.Finished || (a.Mode == "practice" && answers[i] > 0);
                return new { q.Number,q.Page,q.Topic,q.Image,q.Passage,q.PassageText,q.Stem,q.Options,
                    choice=answers[i],key=show ? (int?)q.Answer : null,
                    explanation = show ? explanations[q.Section-1][n-1] : null };
            }).ToArray();
            return new { a.Id,a.Mode,a.Section,a.Deadline,a.Finished,a.Revision,a.Essay,items,
                essayPrompt = a.Mode == "essay" ? essayPrompt : null,
                score = a.Finished && items.Length>0 ? (int?)items.Count(q => q.choice == q.key) : null };
        }
        static string Owner(ClaimsPrincipal p) => p.FindFirstValue(ClaimTypes.NameIdentifier)!;
        async Task Expire(ApplicationDbContext db,string user)
        {
            var now = DateTime.UtcNow;
            await db.Attempts.Where(a => a.UserId == user && !a.Finished && a.Deadline <= now)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.Finished,true).SetProperty(a => a.Revision,a => a.Revision+1));
        }
        api.MapGet("/home", async (ClaimsPrincipal p, ApplicationDbContext db) =>
        {
            var user = Owner(p);
            await Expire(db,user);
            var past = await db.Attempts.Where(a => a.UserId == user).OrderByDescending(a => a.Started)
                .Select(a => new {a.Id,a.Mode,a.Section,a.Started,a.Finished}).ToArrayAsync();
            return Results.Ok(new {name=p.Identity!.Name, past});
        });
        api.MapPost("/start", async (StartRequest req, ClaimsPrincipal p, ApplicationDbContext db) =>
        {
            if (req.Mode is not ("exam" or "practice" or "essay") || req.Section is not (1 or 2))
                return Results.BadRequest();
            var user = Owner(p);
            await Expire(db,user);
            if (await db.Attempts.AnyAsync(a => a.UserId==user && !a.Finished)) return Results.Conflict();
            var numbers = req.Mode == "essay" ? Array.Empty<int>() : Enumerable.Range(1,22).ToArray();
            if (req.Retry is Guid id)
            {
                var previous = await db.Attempts.SingleOrDefaultAsync(a => a.Id==id && a.UserId==user && a.Finished);
                if (req.Mode != "practice" || previous == null || previous.Section != req.Section) return Results.BadRequest();
                var oldNumbers = JsonSerializer.Deserialize<int[]>(previous.Numbers)!;
                var oldAnswers = JsonSerializer.Deserialize<int[]>(previous.Answers)!;
                numbers = oldNumbers.Where((n,i) => oldAnswers[i] != bank[(req.Section,n)].Answer).ToArray();
                if (numbers.Length==0) return Results.BadRequest();
            }
            var a = new Attempt {UserId=user,Mode=req.Mode,Section=req.Section,
                Deadline=req.Mode switch {"exam"=>DateTime.UtcNow.AddMinutes(20),"essay"=>DateTime.UtcNow.AddMinutes(15),_=>null},
                Numbers=JsonSerializer.Serialize(numbers), Answers=JsonSerializer.Serialize(new int[numbers.Length])};
            db.Attempts.Add(a);
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateException ex) when (ex.InnerException is
                Microsoft.Data.Sqlite.SqliteException { SqliteExtendedErrorCode: 2067 } or
                Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 })
            {
                return Results.Conflict();
            }
            return Results.Ok(View(a));
        });
        api.MapGet("/attempt/{id:guid}",async (Guid id, ClaimsPrincipal p, ApplicationDbContext db) =>
        {
            var user=Owner(p);
            await Expire(db,user);
            var a=await db.Attempts.SingleOrDefaultAsync(a=>a.Id==id && a.UserId==user);
            return a==null ? Results.NotFound() : Results.Ok(View(a));
        });
        api.MapPost("/attempt/{id:guid}/{action}",async (Guid id,string action,SaveRequest req,ClaimsPrincipal p,ApplicationDbContext db) =>
        {
            var user=Owner(p);
            await Expire(db,user);
            var a=await db.Attempts.SingleOrDefaultAsync(a=>a.Id==id && a.UserId==user);
            if(a==null) return Results.NotFound();
            if(a.Finished) return Results.Ok(View(a));
            if(req.Revision!=a.Revision) return Results.Conflict();
            if(action=="finish") a.Finished=true;
            else if(action=="save")
            {
                if(a.Mode=="essay")
                {
                    if(req.Essay==null || req.Essay.Length>8000) return Results.BadRequest();
                    a.Essay=req.Essay;
                }
                else
                {
                    var answers=JsonSerializer.Deserialize<int[]>(a.Answers)!;
                    if(req.Index<0 || req.Index>=answers.Length || req.Choice is <1 or >4) return Results.BadRequest();
                    if(a.Mode=="practice" && answers[req.Index]!=0) return Results.Conflict();
                    answers[req.Index]=req.Choice;
                    a.Answers=JsonSerializer.Serialize(answers);
                }
            }
            else return Results.NotFound();
            a.Revision++;
            try { await db.SaveChangesAsync(); } catch(DbUpdateConcurrencyException) { return Results.Conflict(); }
            return Results.Ok(View(a));
        });
    }
}
