using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Riyadh.Archive.Core;
using Riyadh.Archive.Server;

static class LoadChecks
{
    public static async Task Run(Database database,ServerCrypto crypto,HttpClient http,Process server,string root,Action<bool,string> check)
    {
        const int clients=50,documentsPerClient=100,rounds=6;
        var accounts=new List<(string Token,HashSet<Guid> Documents)>();
        var password=Secrets.Password("synthetic-load-password-2026");
        var payload=Convert.ToBase64String(RandomNumberGenerator.GetBytes(2048));
        using(var db=database.Connect())using(var transaction=db.BeginTransaction())
        {
            for(int client=0;client<clients;client++)
            {
                var user=Guid.NewGuid();var token=Secrets.Token();
                IdentityService.Insert(db,user,"+966590"+client.ToString("D6"),user+"@load.invalid","حساب قياس مصطنع","اختبار","اختبار",password,AccountRole.Employee,1,false,crypto);
                using(var session=Database.Cmd(db,"INSERT INTO rr.sessions VALUES(@h,@u,@d,now()+interval '1 hour',@csrf)",("h",Secrets.Hash(token)),("u",user),("d",Guid.NewGuid()),("csrf",Secrets.Token())))session.ExecuteNonQuery();
                var ids=new HashSet<Guid>();
                for(int document=0;document<documentsPerClient;document++)
                {
                    var id=Guid.NewGuid();ids.Add(id);
                    using var insert=Database.Cmd(db,"INSERT INTO rr.documents VALUES(@u,@id,1,@payload,@metadata,now())",("u",user),("id",id),("payload",payload),("metadata",JsonSerializer.Serialize(new DocumentMetadata(id,user,DocumentKind.Supplies,"قياس مصطنع",document.ToString(),"مشروع","شبكة","مورد",DocumentState.Draft,DateTimeOffset.UtcNow,DateTimeOffset.UtcNow,1,null,null))));insert.ExecuteNonQuery();
                }
                accounts.Add((token,ids));
            }
            transaction.Commit();
        }
        var samples=new ConcurrentBag<(bool Initial,double Milliseconds,int Count)>();
        var gate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var jobs=accounts.Select(async account=>
        {
            await gate.Task;long cursor=0;
            for(int round=0;round<rounds;round++)
            {
                using var request=new HttpRequestMessage(HttpMethod.Get,"api/sync/changes?after="+cursor);request.Headers.Authorization=new("Bearer",account.Token);
                var watch=Stopwatch.StartNew();using var response=await http.SendAsync(request);response.EnsureSuccessStatusCode();
                var page=(await response.Content.ReadFromJsonAsync<DocumentChangesPage>())!;watch.Stop();
                if(page.HasMore||page.Changes.Any(x=>!account.Documents.Contains(x.Document.DocumentId)))throw new InvalidDataException("Load response crossed user boundary or lost pagination contract.");
                if(round==0&&!page.Changes.Select(x=>x.Document.DocumentId).ToHashSet().SetEquals(account.Documents))throw new InvalidDataException("Initial load did not include exactly this account's documents.");
                if(round>0&&page.Changes.Count!=0)throw new InvalidDataException("Idle load resent unchanged documents.");
                cursor=page.NextCursor;samples.Add((round==0,watch.Elapsed.TotalMilliseconds,page.Changes.Count));
            }
        }).ToArray();
        var elapsed=Stopwatch.StartNew();gate.SetResult();await Task.WhenAll(jobs);elapsed.Stop();server.Refresh();
        check(samples.Count==clients*rounds,"50 concurrent accounts complete all incremental load requests without errors");
        check(samples.Where(x=>!x.Initial).All(x=>x.Count==0),"idle load sends zero unchanged documents across 50 accounts");
        object Stats(bool initial)
        {
            var values=samples.Where(x=>x.Initial==initial).Select(x=>x.Milliseconds).Order().ToArray();
            return new{requests=values.Length,p50Ms=Math.Round(values[(int)Math.Ceiling(values.Length*.5)-1],2),p95Ms=Math.Round(values[(int)Math.Ceiling(values.Length*.95)-1],2),maxMs=Math.Round(values[^1],2)};
        }
        var report=new{verifiedDate="2026-11-22",scope="Local loopback PostgreSQL/API only; synthetic opaque document payloads; pre-authenticated sessions. Excludes login/OTP, file transfer, Windows UI, internet latency and hosting failover.",clients,documentsPerClient,totalDocuments=clients*documentsPerClient,payloadCharacters=payload.Length,requests=samples.Count,initial=Stats(true),idle=Stats(false),elapsedSeconds=Math.Round(elapsed.Elapsed.TotalSeconds,2),apiPeakWorkingSetBytes=server.PeakWorkingSet64,logicalProcessors=Environment.ProcessorCount,passed=true};
        await File.WriteAllTextAsync(Path.Combine(root,".artifacts","incremental-load-check.json"),JsonSerializer.Serialize(report,new JsonSerializerOptions{WriteIndented=true}));
        Console.WriteLine("Load metrics saved to .artifacts/incremental-load-check.json (synthetic local run).");
    }
}
