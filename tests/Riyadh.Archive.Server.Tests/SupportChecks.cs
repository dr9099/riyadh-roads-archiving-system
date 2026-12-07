using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Riyadh.Archive.Core;
using Riyadh.Archive.Server;

internal static class SupportChecks
{
    public static async Task Run(HttpClient http, Database database, string prefix, AuthResponse owner, AuthResponse employee,
        AuthResponse administrator, string cookie, Action<bool,string> check)
    {
        var journal = new SupportJournal();
        var first = journal.Record(new IOException("sensitive-document-name and password-secret"));
        check(first.Category == "storage" && !JsonSerializer.Serialize(first).Contains("sensitive"), "support journal discards exception messages and paths");
        Parallel.For(0, 240, _ => journal.Record(new Exception("private-body")));
        var page = journal.Read(); var older = journal.Read(page[^1].Sequence);
        check(page.Length == 50 && older.Length == 50 && older.All(x => x.Sequence < page[^1].Sequence), "support journal pages concurrent failures without duplicate entries");
        check(journal.Read(trace:first.Trace).Length == 0 && journal.Read(trace:page[0].Trace).Length == 1, "bounded support journal evicts oldest errors and finds exact trace");
        long before = long.MaxValue; var count = 0;
        while (journal.Read(before) is { Length: >0 } batch) { count += batch.Length; before = batch[^1].Sequence; }
        check(count == SupportJournal.Capacity, "support journal memory cannot grow beyond its fixed capacity");

        async Task<HttpResponseMessage> Send(HttpMethod method, string route, string? token = null)
        {
            using var request = new HttpRequestMessage(method, prefix + route);
            if (token != null) request.Headers.Authorization = new("Bearer", token);
            if (method == HttpMethod.Post) request.Content = JsonContent.Create(new { });
            return await http.SendAsync(request);
        }
        foreach (var (token, expected) in new[] { ((string?)null,HttpStatusCode.Unauthorized), (employee.Token,HttpStatusCode.Forbidden), (administrator.Token,HttpStatusCode.Forbidden) })
        {
            using var denied = await Send(HttpMethod.Get, "/support/incidents", token);
            check(denied.StatusCode == expected, "support incidents reject unauthorized role " + expected);
            using var account = await Send(HttpMethod.Get, "/users/" + employee.User.Id + "/support", token);
            check(account.StatusCode == expected, "support account state rejects unauthorized role " + expected);
        }
        // Induce a real query failure only in the disposable, randomly named integration database.
        string trace;
        using (var db = database.Connect())
        {
            using (var rename = Database.Cmd(db, "ALTER TABLE rr.activity RENAME TO support_test_activity")) rename.ExecuteNonQuery();
            try
            {
                using var failure = await Send(HttpMethod.Get, "/activity", owner.Token);
                var body = await failure.Content.ReadAsStringAsync();
                trace = JsonDocument.Parse(body).RootElement.GetProperty("trace").GetString()!;
                check(failure.StatusCode == HttpStatusCode.InternalServerError && !body.Contains("activity") && trace.Length == 32,
                    "unexpected server failure returns only a safe diagnostic reference");
            }
            finally { using var restore = Database.Cmd(db, "ALTER TABLE rr.support_test_activity RENAME TO activity"); restore.ExecuteNonQuery(); }
        }
        using (var result = await Send(HttpMethod.Get, "/support/incidents?trace=" + trace, owner.Token))
        {
            result.EnsureSuccessStatusCode(); var body = await result.Content.ReadAsStringAsync(); var rows = JsonDocument.Parse(body).RootElement.GetProperty("entries");
            check(rows.GetArrayLength() == 1 && rows[0].GetProperty("category").GetString() == "database" && !body.Contains("activity") && !body.Contains(prefix),
                "owner resolves a real failure trace without SQL or private route leakage");
        }
        var route = "/users/" + employee.User.Id;
        DateTime? leaseBefore;
        using (var result = await Send(HttpMethod.Get, route + "/support", owner.Token))
        {
            result.EnsureSuccessStatusCode(); var data = JsonDocument.Parse(await result.Content.ReadAsStringAsync()).RootElement;
            leaseBefore = data.GetProperty("leaseExpiresUtc").GetDateTime();
            check(data.GetProperty("activeSessions").GetInt64() > 0 && data.EnumerateObject().Count() == 6,
                "owner account diagnostics expose only six approved operational fields");
        }
        using (var missing = await Send(HttpMethod.Get, "/users/" + Guid.NewGuid() + "/support", owner.Token))
            check(missing.StatusCode == HttpStatusCode.NotFound, "support rejects nonexistent accounts");
        using (var denied = await Send(HttpMethod.Post, route + "/revoke-sessions", administrator.Token))
            check(denied.StatusCode == HttpStatusCode.Forbidden, "administrator cannot use owner session recovery tool");
        using (var request = new HttpRequestMessage(HttpMethod.Post, prefix + route + "/revoke-sessions") { Content = JsonContent.Create(new { }) })
        {
            request.Headers.Add("Cookie", cookie); using var denied = await http.SendAsync(request);
            check(denied.StatusCode == HttpStatusCode.Forbidden, "support session revocation requires cookie CSRF protection");
        }
        using (var result = await Send(HttpMethod.Post, route + "/revoke-sessions", owner.Token))
            check(result.IsSuccessStatusCode, "owner revokes account sessions without deleting work");
        using (var request = new HttpRequestMessage(HttpMethod.Get, "api/catalog"))
        {
            request.Headers.Authorization = new("Bearer", employee.Token); using var denied = await http.SendAsync(request);
            check(denied.StatusCode == HttpStatusCode.Unauthorized, "revoked session immediately loses server access");
        }
        using (var result = await Send(HttpMethod.Get, route + "/support", owner.Token))
        {
            var data = JsonDocument.Parse(await result.Content.ReadAsStringAsync()).RootElement;
            check(data.GetProperty("activeSessions").GetInt64() == 0 && data.GetProperty("leaseExpiresUtc").GetDateTime() == leaseBefore,
                "session revocation preserves outstanding offline lease and single-writer protection");
        }
        using (var db = database.Connect())
        using (var query = Database.Cmd(db, "SELECT count(*) FROM rr.activity WHERE actor=@a AND target=@t AND action='support_sessions_revoked'", ("a", owner.User.Id), ("t", employee.User.Id)))
            check(Convert.ToInt64(query.ExecuteScalar()) == 1, "support intervention is attributed to owner in durable audit trail");
    }
}
