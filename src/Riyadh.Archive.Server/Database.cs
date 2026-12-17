using System.Data;
using System.Text.Json;
using Npgsql;

namespace Riyadh.Archive.Server;

public sealed class Database(IConfiguration config)
{
    const int CurrentDatabaseVersion = 6;

    public NpgsqlConnection Connect()
    {
        var connection = NewConnection();
        try { connection.Open(); return connection; }
        catch { connection.Dispose(); throw; }
    }
    public async Task<NpgsqlConnection> ConnectAsync(CancellationToken cancellation)
    {
        var connection = NewConnection();
        try { await connection.OpenAsync(cancellation); return connection; }
        catch { await connection.DisposeAsync(); throw; }
    }
    NpgsqlConnection NewConnection() => new(DatabaseConfiguration.Resolve(config));
    public static NpgsqlCommand Cmd(NpgsqlConnection db,string sql,params (string,object?)[] args)
    {
        var cmd=new NpgsqlCommand(sql,db);foreach(var (key,value) in args)cmd.Parameters.AddWithValue(key,value??DBNull.Value);return cmd;
    }
    public void Migrate()
    {
        using var db=Connect();
        // Restarting an API on the installed schema must not contend on migration or table locks.
        if (HasSchema(db, CurrentDatabaseVersion)) return;
        using var tx=db.BeginTransaction();
        using(var timeout=Cmd(db,"SET LOCAL lock_timeout = '5s'"))timeout.ExecuteNonQuery();
        using(var gate=Cmd(db,"SELECT pg_advisory_xact_lock(78235521)"))gate.ExecuteNonQuery();
        if (HasSchema(db, CurrentDatabaseVersion)) { tx.Commit(); return; }
        if (!HasSchema(db, 3)) InstallArchiveSchema(db);
        if (!HasSchema(db, 4)) {
        using var admission = Cmd(db, """
          CREATE TABLE rr.login_admission(
              kind smallint NOT NULL,
              bucket bytea NOT NULL,
              attempts integer NOT NULL,
              expires_at timestamptz NOT NULL,
              PRIMARY KEY(kind,bucket));
          CREATE INDEX login_admission_expiry ON rr.login_admission(expires_at);
          INSERT INTO rr.schema_versions(version) VALUES(@version);
          """, ("version", 4));
        admission.ExecuteNonQuery();
        }
        if (!HasSchema(db, 5)) {
        using var files = Cmd(db, """
          CREATE TABLE rr.file_uploads(id uuid PRIMARY KEY,owner uuid NOT NULL REFERENCES rr.users(id),file_id uuid NOT NULL,length bigint NOT NULL CHECK(length BETWEEN 1 AND 73400320),sha256 text NOT NULL,ready boolean NOT NULL DEFAULT false,expires timestamptz NOT NULL DEFAULT now()+interval '1 hour');
          CREATE INDEX file_upload_expiry ON rr.file_uploads(expires) WHERE NOT ready;
          CREATE INDEX file_upload_owner ON rr.file_uploads(owner) WHERE NOT ready;
          CREATE TABLE rr.file_upload_chunks(upload_id uuid NOT NULL REFERENCES rr.file_uploads(id) ON DELETE CASCADE,part int NOT NULL CHECK(part BETWEEN 0 AND 69),payload bytea NOT NULL CHECK(octet_length(payload)<=1048604),PRIMARY KEY(upload_id,part));
          CREATE TABLE rr.cloud_files(file_id uuid PRIMARY KEY REFERENCES rr.files(id),upload_id uuid UNIQUE NOT NULL REFERENCES rr.file_uploads(id));
          INSERT INTO rr.schema_versions(version) VALUES(5);
          """);
        files.ExecuteNonQuery();
        }
        using(var invites=Cmd(db,"""
          CREATE TABLE rr.account_invites(id uuid PRIMARY KEY,hash text UNIQUE NOT NULL,phone text NOT NULL,email text NOT NULL,issuer uuid NOT NULL REFERENCES rr.users(id),created timestamptz NOT NULL DEFAULT now(),expires timestamptz NOT NULL,revoked boolean NOT NULL DEFAULT false,redeemed_by uuid REFERENCES rr.users(id));
          CREATE INDEX account_invites_issuer ON rr.account_invites(issuer);
          INSERT INTO rr.schema_versions(version) VALUES(6);
          """))invites.ExecuteNonQuery();
        tx.Commit();
    }

    static void InstallArchiveSchema(NpgsqlConnection db)
    {
        using var cmd = Cmd(db, """
          CREATE SCHEMA IF NOT EXISTS rr;
          CREATE TABLE IF NOT EXISTS rr.users(id uuid PRIMARY KEY,phone text UNIQUE NOT NULL,email text UNIQUE NOT NULL,name text NOT NULL,job text NOT NULL,department text NOT NULL,password text NOT NULL,role int NOT NULL DEFAULT 0,approval int NOT NULL DEFAULT 0,disabled boolean NOT NULL DEFAULT false,rotate boolean NOT NULL DEFAULT false,vault_key bytea NOT NULL,admin_note text NOT NULL DEFAULT '',created timestamptz NOT NULL DEFAULT now());
          CREATE TABLE IF NOT EXISTS rr.sessions(hash text PRIMARY KEY,user_id uuid NOT NULL REFERENCES rr.users(id),device uuid NOT NULL,expires timestamptz NOT NULL,csrf text NOT NULL);
          CREATE INDEX IF NOT EXISTS sessions_user ON rr.sessions(user_id);
          CREATE TABLE IF NOT EXISTS rr.leases(user_id uuid PRIMARY KEY REFERENCES rr.users(id),device uuid NOT NULL,generation bigint NOT NULL,verified timestamptz NOT NULL,expires timestamptz NOT NULL);
          CREATE TABLE IF NOT EXISTS rr.otp(id uuid PRIMARY KEY,phone text NOT NULL,purpose text NOT NULL,hash text NOT NULL,expires timestamptz NOT NULL,attempts int NOT NULL DEFAULT 0);
          CREATE TABLE IF NOT EXISTS rr.tickets(hash text PRIMARY KEY,phone text NOT NULL,purpose text NOT NULL,expires timestamptz NOT NULL);
          CREATE TABLE IF NOT EXISTS rr.documents(user_id uuid NOT NULL REFERENCES rr.users(id),id uuid NOT NULL,revision bigint NOT NULL,payload text NOT NULL,metadata text NOT NULL,updated timestamptz NOT NULL,PRIMARY KEY(user_id,id));
          CREATE TABLE IF NOT EXISTS rr.receipts(user_id uuid NOT NULL,operation uuid NOT NULL,hash text NOT NULL,result text NOT NULL,PRIMARY KEY(user_id,operation));
          CREATE TABLE IF NOT EXISTS rr.document_versions(user_id uuid NOT NULL,id uuid NOT NULL,revision bigint NOT NULL,payload text NOT NULL,metadata text NOT NULL,updated timestamptz NOT NULL,PRIMARY KEY(user_id,id,revision));
          CREATE INDEX IF NOT EXISTS documents_changes ON rr.documents(user_id,updated,id);
          CREATE TABLE IF NOT EXISTS rr.catalog(id uuid PRIMARY KEY,kind text NOT NULL,name text NOT NULL,active boolean NOT NULL DEFAULT true,used boolean NOT NULL DEFAULT false,UNIQUE(kind,name));
          CREATE TABLE IF NOT EXISTS rr.supplier_networks(supplier_id uuid NOT NULL REFERENCES rr.catalog(id) ON DELETE CASCADE,network_id uuid NOT NULL REFERENCES rr.catalog(id),PRIMARY KEY(supplier_id,network_id));
          CREATE INDEX IF NOT EXISTS supplier_network_network ON rr.supplier_networks(network_id);
          CREATE TABLE IF NOT EXISTS rr.activity(id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,actor uuid NOT NULL,action text NOT NULL,target uuid,at timestamptz NOT NULL DEFAULT now());
          CREATE TABLE IF NOT EXISTS rr.chat(id uuid PRIMARY KEY,sender uuid NOT NULL REFERENCES rr.users(id),recipient uuid NOT NULL REFERENCES rr.users(id),body bytea NOT NULL,at timestamptz NOT NULL DEFAULT now());
          CREATE INDEX IF NOT EXISTS chat_pair ON rr.chat(sender,recipient,at);
          CREATE TABLE IF NOT EXISTS rr.settings(name text PRIMARY KEY,value text NOT NULL);
          CREATE TABLE IF NOT EXISTS rr.personal(user_id uuid NOT NULL REFERENCES rr.users(id),name text NOT NULL,revision bigint NOT NULL,payload text NOT NULL,PRIMARY KEY(user_id,name));
          CREATE TABLE IF NOT EXISTS rr.personal_versions(user_id uuid NOT NULL,name text NOT NULL,revision bigint NOT NULL,payload text NOT NULL,PRIMARY KEY(user_id,name,revision));
          CREATE INDEX IF NOT EXISTS activity_actor_time ON rr.activity(actor,at DESC);
          CREATE TABLE IF NOT EXISTS rr.private_history(sequence bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,user_id uuid NOT NULL REFERENCES rr.users(id),id uuid NOT NULL,document_id uuid NOT NULL,audit_payload text NOT NULL,previous_payload text,UNIQUE(user_id,id));
          CREATE INDEX IF NOT EXISTS private_history_user_sequence ON rr.private_history(user_id,sequence);
          CREATE TABLE IF NOT EXISTS rr.files(id uuid PRIMARY KEY,owner uuid NOT NULL REFERENCES rr.users(id),recipient uuid,sha256 text NOT NULL,length bigint NOT NULL,ready boolean NOT NULL DEFAULT false);
          CREATE TABLE IF NOT EXISTS rr.schema_versions(version int PRIMARY KEY,applied timestamptz NOT NULL DEFAULT now());
          INSERT INTO rr.schema_versions(version) VALUES(1) ON CONFLICT DO NOTHING;
          CREATE TABLE IF NOT EXISTS rr.document_change_clock(user_id uuid PRIMARY KEY REFERENCES rr.users(id),value bigint NOT NULL);
          CREATE TABLE IF NOT EXISTS rr.document_formats(user_id uuid NOT NULL,id uuid NOT NULL,version int NOT NULL,PRIMARY KEY(user_id,id));
          CREATE TABLE IF NOT EXISTS rr.document_changes(user_id uuid NOT NULL,id uuid NOT NULL,sequence bigint NOT NULL,PRIMARY KEY(user_id,id),UNIQUE(user_id,sequence));
          CREATE OR REPLACE FUNCTION rr.track_document_change() RETURNS trigger LANGUAGE plpgsql AS $body$
          DECLARE next_sequence bigint;
          BEGIN
            INSERT INTO rr.document_change_clock VALUES(NEW.user_id,1)
            ON CONFLICT(user_id) DO UPDATE SET value=rr.document_change_clock.value+1 RETURNING value INTO next_sequence;
            INSERT INTO rr.document_changes VALUES(NEW.user_id,NEW.id,next_sequence)
            ON CONFLICT(user_id,id) DO UPDATE SET sequence=excluded.sequence;
            RETURN NEW;
          END $body$;
          DO $migration$
          BEGIN
            IF NOT EXISTS(SELECT 1 FROM rr.schema_versions WHERE version=2) THEN
              LOCK TABLE rr.documents IN SHARE ROW EXCLUSIVE MODE;
              INSERT INTO rr.document_changes SELECT user_id,id,row_number() OVER(PARTITION BY user_id ORDER BY id) FROM rr.documents;
              INSERT INTO rr.document_change_clock SELECT user_id,max(sequence) FROM rr.document_changes GROUP BY user_id;
              CREATE TRIGGER document_change AFTER INSERT OR UPDATE ON rr.documents FOR EACH ROW EXECUTE FUNCTION rr.track_document_change();
              INSERT INTO rr.schema_versions(version) VALUES(2);
            END IF;
          END $migration$;
          INSERT INTO rr.schema_versions(version) VALUES(3) ON CONFLICT DO NOTHING;
          """);
        cmd.ExecuteNonQuery();
    }

    static bool HasSchema(NpgsqlConnection db, int version)
    {
        using (var table = Cmd(db, "SELECT to_regclass('rr.schema_versions') IS NOT NULL"))
            if (table.ExecuteScalar() is not true) return false;

        using var installed = Cmd(db,
            "SELECT EXISTS(SELECT FROM rr.schema_versions WHERE version=@version)",
            ("version", version));
        return installed.ExecuteScalar() is true;
    }
    public static void Audit(NpgsqlConnection db,Guid actor,string action,Guid? target=null)
    {using var cmd=Cmd(db,"INSERT INTO rr.activity(actor,action,target) VALUES(@a,@b,@c)",("a",actor),("b",action),("c",target));cmd.ExecuteNonQuery();}
    public static T ReadJson<T>(string text)=>JsonSerializer.Deserialize<T>(text)??throw new InvalidDataException();
}
