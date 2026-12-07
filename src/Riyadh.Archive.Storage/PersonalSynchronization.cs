using Microsoft.Data.Sqlite;
using Riyadh.Archive.Core;
namespace Riyadh.Archive.Storage;
public sealed partial class ArchiveStore
{
    void MarkPersonalChanged(string name,SqliteTransaction tx)
    {
        if(name is not("notes" or "preferences" or "avatar"))return;
        using var cmd=Command("INSERT INTO personal_sync(user_id,name,local_rev) VALUES($u,$n,1) ON CONFLICT(user_id,name) DO UPDATE SET local_rev=local_rev+1",("$u",UserId.ToString()),("$n",name));cmd.Transaction=tx;cmd.ExecuteNonQuery();
    }
    public PersonalPut? NextPersonalUpload()
    {
        _access.RequireWrite();using var tx=_db.BeginTransaction();string name;long local,server;Guid operation;byte[] payload;
        using(var cmd=Command("SELECT s.name,s.local_rev,s.server_rev,s.operation,s.payload,s.operation_rev,p.payload FROM personal_sync s JOIN personal p ON p.user_id=s.user_id AND p.name=s.name WHERE s.user_id=$u AND s.local_rev>s.uploaded_rev ORDER BY s.name LIMIT 1",("$u",UserId.ToString())))
        {
            cmd.Transaction=tx;using var r=cmd.ExecuteReader();if(!r.Read())return null;name=r.GetString(0);server=r.GetInt64(2);
            if(r.IsDBNull(3)){operation=Guid.NewGuid();local=r.GetInt64(1);payload=(byte[])r[6];}
            else{operation=Guid.Parse(r.GetString(3));local=r.GetInt64(5);payload=(byte[])r[4];}
        }
        using(var freeze=Command("UPDATE personal_sync SET operation=$o,payload=$p,operation_rev=$r WHERE user_id=$u AND name=$n",("$o",operation.ToString()),("$p",payload),("$r",local),("$u",UserId.ToString()),("$n",name))){freeze.Transaction=tx;freeze.ExecuteNonQuery();}tx.Commit();return new(operation,name,server,local,Convert.ToBase64String(payload));
    }
    public void AcknowledgePersonal(Guid operation,PersonalResult result)
    {
        using var cmd=Command("UPDATE personal_sync SET uploaded_rev=operation_rev,server_rev=$s,operation=NULL,payload=NULL,operation_rev=NULL WHERE user_id=$u AND name=$n AND operation=$o AND operation_rev=$r",("$s",result.ServerRevision),("$u",UserId.ToString()),("$n",result.Name),("$o",operation.ToString()),("$r",result.LocalRevision));if(cmd.ExecuteNonQuery()!=1)throw new InvalidDataException("إقرار مزامنة شخصية غير مطابق.");
    }
    public bool PersonalPending(string name){using var cmd=Command("SELECT count(*) FROM personal_sync WHERE user_id=$u AND name=$n AND local_rev>uploaded_rev",("$u",UserId.ToString()),("$n",name));return Convert.ToInt32(cmd.ExecuteScalar())>0;}
    public long PersonalServerRevision(string name){using var cmd=Command("SELECT server_rev FROM personal_sync WHERE user_id=$u AND name=$n",("$u",UserId.ToString()),("$n",name));return Convert.ToInt64(cmd.ExecuteScalar()??0L);}
    public T DecodePersonal<T>(RemotePersonal remote)=>_crypto.OpenObject<T>(Convert.FromBase64String(remote.EncryptedPayload),$"{UserId:N}/personal/{remote.Name}");
    public void ApplyPersonal(RemotePersonal remote,bool resolveConflict=false,string reason="")
    {
        _access.RequireUser(UserId);if(remote.Name is not("notes" or "preferences" or "avatar"))throw new InvalidDataException();
        DecodePersonal<System.Text.Json.JsonElement>(remote);if(!resolveConflict&&PersonalPending(remote.Name))throw new InvalidOperationException("توجد تعديلات شخصية محلية غير متزامنة.");
        if(resolveConflict){_access.RequireWrite();if(string.IsNullOrWhiteSpace(reason))throw new InvalidOperationException("سبب حسم التعارض مطلوب.");}
        using var tx=_db.BeginTransaction();
        if(resolveConflict)RememberPersonal(remote.Name,reason,tx);
        using(var put=Command("INSERT INTO personal VALUES($u,$n,$p) ON CONFLICT(user_id,name) DO UPDATE SET payload=excluded.payload",("$u",UserId.ToString()),("$n",remote.Name),("$p",Convert.FromBase64String(remote.EncryptedPayload)))){put.Transaction=tx;put.ExecuteNonQuery();}
        using(var state=Command("INSERT INTO personal_sync(user_id,name,server_rev) VALUES($u,$n,$s) ON CONFLICT(user_id,name) DO UPDATE SET server_rev=excluded.server_rev,uploaded_rev=local_rev,operation=NULL,payload=NULL,operation_rev=NULL",("$u",UserId.ToString()),("$n",remote.Name),("$s",remote.ServerRevision))){state.Transaction=tx;state.ExecuteNonQuery();}tx.Commit();
    }
    void RememberPersonal(string name,string reason,SqliteTransaction tx)
    {
        using var current=Command("SELECT payload FROM personal WHERE user_id=$u AND name=$n",("$u",UserId.ToString()),("$n",name));current.Transaction=tx;var previous=current.ExecuteScalar() as byte[];if(previous==null)return;
        var id=Guid.NewGuid();using var history=Command("INSERT INTO personal_history VALUES($id,$u,$n,$p)",("$id",id.ToString()),("$u",UserId.ToString()),("$n",name),("$p",_crypto.SealObject(new{reason,at=DateTimeOffset.UtcNow,previous},$"{UserId:N}/personal-history/{id:N}")));history.Transaction=tx;history.ExecuteNonQuery();
    }
    public void RebasePersonal(RemotePersonal remote,string reason)
    {
        _access.RequireWrite();if(string.IsNullOrWhiteSpace(reason))throw new InvalidOperationException("سبب حسم التعارض مطلوب.");using var tx=_db.BeginTransaction();RememberPersonal(remote.Name,reason,tx);
        using var cmd=Command("UPDATE personal_sync SET server_rev=$r,operation=NULL,payload=NULL,operation_rev=NULL WHERE user_id=$u AND name=$n",("$r",remote.ServerRevision),("$u",UserId.ToString()),("$n",remote.Name));cmd.Transaction=tx;cmd.ExecuteNonQuery();tx.Commit();
    }
}
