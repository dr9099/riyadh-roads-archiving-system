using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Riyadh.Archive.Core;
using Riyadh.Archive.Server;

internal static class LoginAdmissionChecks
{
    internal static async Task Run(Database database, ServerCrypto crypto, HttpClient first, HttpClient second,
        string password, string root, Action<bool,string> check)
    {
        const int staffCount = 50;
        var users = Enumerable.Range(0, staffCount).Select(i =>
        {
            var id = Guid.NewGuid();
            return (Id: id, Phone: $"+966591{i:D6}", Email: $"{id:N}@admission.invalid", Device: Guid.NewGuid());
        }).ToArray();
        var passwordHash = Secrets.Password(password);
        using (var db = database.Connect())
        {
            foreach (var user in users)
                IdentityService.Insert(db, user.Id, user.Phone, user.Email, "اختبار الدخول", "اختبار", "اختبار",
                    passwordHash, AccountRole.Employee, 1, false, crypto);
        }

        var begin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Match the deployed Windows client's request deadline for the simultaneous login burst.
        using var burst = new HttpClient { BaseAddress=first.BaseAddress, Timeout=TimeSpan.FromSeconds(30) };
        var requests = users.Select(async user =>
        {
            await begin.Task;
            var watch=Stopwatch.StartNew();
            try
            {
                using var response = await burst.PostAsJsonAsync("api/auth/login", new LoginRequest(user.Phone,password,user.Device));
                if (!response.IsSuccessStatusCode) return (Ok:false, Status:(int)response.StatusCode, Milliseconds:watch.Elapsed.TotalMilliseconds);
                var result = await response.Content.ReadFromJsonAsync<AuthResponse>();
                return (Ok:result?.User.Id == user.Id && result.SignedLease is not null, Status:(int)response.StatusCode, Milliseconds:watch.Elapsed.TotalMilliseconds);
            }
            catch (OperationCanceledException) { return (Ok:false, Status:0, Milliseconds:watch.Elapsed.TotalMilliseconds); }
        }).ToArray();
        var elapsed = Stopwatch.StartNew();
        begin.SetResult();
        var results = await Task.WhenAll(requests);
        elapsed.Stop();
        var timings=results.Select(x=>x.Milliseconds).Order().ToArray();
        var report=new{verifiedUtc=DateTimeOffset.UtcNow,successfulConcurrentLogins=results.Count(x => x.Ok),
            elapsedSeconds=Math.Round(elapsed.Elapsed.TotalSeconds,2),p95Milliseconds=Math.Round(timings[(int)Math.Ceiling(timings.Length*.95)-1],2),
            statusCounts=results.GroupBy(x=>x.Status).ToDictionary(group=>group.Key,group=>group.Count()), logicalProcessors=Environment.ProcessorCount,
            clientDeadlineSeconds=30, sharedNetworkLimit=LoginAdmission.NetworkLimit, sharedIdentityLimit=LoginAdmission.IdentityLimit,
            windowSeconds=LoginAdmission.WindowSeconds, productionHostingTested=false,
            scope="Two local API processes and one PostgreSQL database. The 50 valid simultaneous logins use one API process and loopback address."};
        await File.WriteAllTextAsync(Path.Combine(root,".artifacts","login-admission-checks.json"),
            JsonSerializer.Serialize(report,new JsonSerializerOptions{WriteIndented=true}));
        check(results.All(x => x.Ok), $"50 employees behind one IP sign in concurrently through the same API instance ({report.elapsedSeconds}s)");

        var worker = users[0];
        for (var i=0; i<LoginAdmission.IdentityLimit-1; i++)
        {
            var client = i%2==0 ? second : first;
            var alias = i%2==0 ? worker.Email.ToUpperInvariant() : worker.Phone.Insert(4," - ");
            using var response = await client.PostAsJsonAsync("api/auth/login",new LoginRequest(alias,"synthetic wrong password",worker.Device));
            if(response.StatusCode!=HttpStatusCode.Unauthorized)
                throw new InvalidOperationException($"Expected an ordinary credential refusal, received {(int)response.StatusCode}.");
        }
        using(var response = await second.PostAsJsonAsync("api/auth/login",new LoginRequest(worker.Email,password,worker.Device)))
            check(response.StatusCode==HttpStatusCode.TooManyRequests&&response.Headers.RetryAfter?.Delta==TimeSpan.FromMinutes(1),
                "phone and email share the same short account window across API instances");

        var coworker = users[1];
        using(var response = await first.PostAsJsonAsync("api/auth/login",new LoginRequest(coworker.Phone,password,coworker.Device)))
            check(response.IsSuccessStatusCode,"one account reaching its limit does not block other employees on the same IP");

        const string unknown = "test-unknown@admission.invalid";
        for(var i=0;i<LoginAdmission.IdentityLimit;i++)
        {
            var client=i%2==0?first:second;
            using var response=await client.PostAsJsonAsync("api/auth/login",new LoginRequest(unknown,password,Guid.NewGuid()));
            if(response.StatusCode!=HttpStatusCode.Unauthorized)
                throw new InvalidOperationException("Expected the generic invalid login response for a synthetic unknown identity.");
        }
        using(var response=await second.PostAsJsonAsync("api/auth/login",new LoginRequest(unknown,password,Guid.NewGuid())))
            check(response.StatusCode==HttpStatusCode.TooManyRequests,"an unknown identity receives the same capped admission response");

        using(var db=database.Connect())
        using(var set=Database.Cmd(db,"UPDATE rr.login_admission SET attempts=@limit, expires_at=now()+interval '1 minute' WHERE kind=0",("limit",LoginAdmission.NetworkLimit)))
            if(set.ExecuteNonQuery()!=1)throw new InvalidOperationException("Expected exactly one shared loopback network bucket.");
        using(var response=await second.PostAsJsonAsync("api/auth/login",new LoginRequest(coworker.Phone,password,coworker.Device)))
            check(response.StatusCode==HttpStatusCode.TooManyRequests,"the second instance honors the shared network ceiling");

        using(var db=database.Connect())
        using(var expire=Database.Cmd(db,"UPDATE rr.login_admission SET expires_at=now()-interval '2 seconds' WHERE kind=0 OR (kind=1 AND bucket=@key)",("key",crypto.LoginBucket(1,worker.Id.ToString("N")))))
            expire.ExecuteNonQuery();
        using(var response=await first.PostAsJsonAsync("api/auth/login",new LoginRequest(worker.Phone,password,worker.Device)))
            check(response.IsSuccessStatusCode,"the network and account windows reset after expiry");

        var admission=new LoginAdmission(database,crypto,NullLogger<LoginAdmission>.Instance);
        using(var db=database.Connect())
        using(var expire=Database.Cmd(db,"UPDATE rr.login_admission SET expires_at=now()-interval '2 seconds' WHERE kind=2"))
            expire.ExecuteNonQuery();
        var purged=await admission.PurgeExpired(CancellationToken.None);
        using(var response=await second.PostAsJsonAsync("api/auth/login",new LoginRequest(coworker.Email,password,coworker.Device)))
            check(purged>=1&&response.IsSuccessStatusCode,"expired counters are cleaned while active users retain access");
        admission.Dispose();

    }
}
