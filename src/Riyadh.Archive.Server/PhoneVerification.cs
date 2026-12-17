using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Npgsql;
using Riyadh.Archive.Core;

namespace Riyadh.Archive.Server;
public sealed class PhoneVerification(Database database,ServerCrypto crypto,IConfiguration config,IHttpClientFactory clients)
{
    public async Task<object> Start(OtpRequest request,CancellationToken cancel)
    {
        if(config["RR_REGISTRATION_MODE"]!="whatsapp")throw new ApiException(503,"التحقق بالرسائل غير مفعّل. اطلب دعوة أو استعادة الحساب من الأدمن.");
        var phone=Secrets.Phone(request.Phone);if(request.Purpose is not ("register" or "reset" or "change-phone"))throw new ApiException(400,"غرض التحقق غير صالح.");
        var token=config["RR_WHATSAPP_TOKEN"];var number=config["RR_WHATSAPP_PHONE_ID"];var template=config["RR_WHATSAPP_TEMPLATE"];var version=config["RR_WHATSAPP_API_VERSION"];
        if(string.IsNullOrWhiteSpace(token)||string.IsNullOrWhiteSpace(number)||string.IsNullOrWhiteSpace(template)||string.IsNullOrWhiteSpace(version))throw new ApiException(503,"خدمة التحقق لم تُجهز بعد. تواصل مع مسؤول النظام.");
        using var db=database.Connect();using var tx=db.BeginTransaction();
        using(var gate=Database.Cmd(db,"SELECT pg_advisory_xact_lock(hashtext(@p))",("p",phone)))gate.ExecuteNonQuery();
        using(var recent=Database.Cmd(db,"SELECT count(*) FROM rr.otp WHERE phone=@p AND expires>now()+interval '4 minutes'",("p",phone)))if(Convert.ToInt64(recent.ExecuteScalar())>0)throw new ApiException(429,"انتظر دقيقة قبل طلب رمز آخر.");
        var code=RandomNumberGenerator.GetInt32(100000,1000000).ToString();var id=Guid.NewGuid();
        using(var cmd=Database.Cmd(db,"INSERT INTO rr.otp(id,phone,purpose,hash,expires) VALUES(@id,@p,@purpose,@h,now()+interval '5 minutes')",("id",id),("p",phone),("purpose",request.Purpose),("h",crypto.OtpHash(phone,request.Purpose,code))))cmd.ExecuteNonQuery();
        var http=clients.CreateClient("whatsapp");using var message=new HttpRequestMessage(HttpMethod.Post,$"https://graph.facebook.com/{Uri.EscapeDataString(version)}/{Uri.EscapeDataString(number)}/messages");
        message.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
        message.Content=JsonContent.Create(new{messaging_product="whatsapp",to=phone.TrimStart('+'),type="template",template=new{name=template,language=new{code=config["RR_WHATSAPP_LANGUAGE"]??"ar"},components=new object[]{new{type="body",parameters=new[]{new{type="text",text=code}}},new{type="button",sub_type="url",index="0",parameters=new[]{new{type="text",text=code}}}}}});
        using var response=await http.SendAsync(message,cancel);if(!response.IsSuccessStatusCode)throw new ApiException(503,"تعذر إرسال رمز التحقق. حاول لاحقاً.");tx.Commit();
        return new{challengeId=id,expiresInSeconds=300};
    }
    public object Verify(OtpVerify request)
    {
        if(!Guid.TryParse(request.ChallengeId,out var id)||request.Code.Length!=6)throw new ApiException(400,"رمز التحقق غير صالح.");
        using var db=database.Connect();using var tx=db.BeginTransaction();string phone,purpose,hash;
        using(var cmd=Database.Cmd(db,"UPDATE rr.otp SET attempts=attempts+1 WHERE id=@id AND expires>now() AND attempts<5 RETURNING phone,purpose,hash",("id",id)))
        using(var r=cmd.ExecuteReader()){if(!r.Read())throw new ApiException(400,"انتهى الرمز أو تجاوز عدد المحاولات.");phone=r.GetString(0);purpose=r.GetString(1);hash=r.GetString(2);}
        if(!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(hash),Convert.FromHexString(crypto.OtpHash(phone,purpose,request.Code)))){tx.Commit();throw new ApiException(400,"رمز التحقق غير صحيح.");}
        using(var del=Database.Cmd(db,"DELETE FROM rr.otp WHERE id=@id",("id",id)))del.ExecuteNonQuery();var ticket=Secrets.Token();
        using(var cmd=Database.Cmd(db,"INSERT INTO rr.tickets VALUES(@h,@p,@purpose,now()+interval '10 minutes')",("h",Secrets.Hash(ticket)),("p",phone),("purpose",purpose)))cmd.ExecuteNonQuery();tx.Commit();return new{ticket};
    }
    public static string Consume(NpgsqlConnection db,string ticket,string purpose)
    {using var cmd=Database.Cmd(db,"DELETE FROM rr.tickets WHERE hash=@h AND purpose=@p AND expires>now() RETURNING phone",("h",Secrets.Hash(ticket)),("p",purpose));return cmd.ExecuteScalar() as string??throw new ApiException(400,"انتهى تصريح التحقق أو تم استخدامه.");}
}
