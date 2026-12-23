using System.Net;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Core.Transport;

public sealed partial class YinwyrWireClient
{
    internal Task<RelayPutResult> PutOwnerEnvelopeAsync(byte[] target,byte[] deliveryId,byte[] ciphertext,
        byte[] digest,long expiry,CancellationToken ct)
    {
        using var w=new CborCanonicalWriter();
        w.WriteMapHeader(5);
        w.WriteInt(1);w.WriteBytes(target);
        w.WriteInt(2);w.WriteBytes(deliveryId);
        w.WriteInt(3);w.WriteBytes(ciphertext);
        w.WriteInt(4);w.WriteBytes(digest);
        w.WriteInt(5);w.WriteInt(expiry);
        return PutAuthenticatedEnvelopeAsync("/v1/owner/put",w.ToArray(),ct);
    }

    private async Task<RelayPutResult> PutAuthenticatedEnvelopeAsync(string route,byte[] body,CancellationToken ct)
    {
        if(string.IsNullOrEmpty(activeSessionToken)||deviceProofKey is null)
            throw new InvalidOperationException("Linked service session required.");
        using var request=BuildCborPost(route,body,includeSession:true);
        using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct).ConfigureAwait(false);
        bool busy=response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable;
        if(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created)
            return new RelayPutResult(true,false,false,null);
        long? delay=ReadRetryAfterSeconds(response.Headers);
        if(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        {
            byte[] errorBody=await ReadBoundedBytesAsync(response.Content,8192,ct).ConfigureAwait(false);
            return new RelayPutResult(false,false,false,delay,true,ReadServiceErrorCode(errorBody));
        }
        return new RelayPutResult(false,response.StatusCode==HttpStatusCode.Conflict,busy,delay);
    }
}
