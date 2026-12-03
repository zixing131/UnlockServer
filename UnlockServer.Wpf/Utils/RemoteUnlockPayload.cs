using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace UnlockServer
{
    [DataContract]
    internal sealed class RemoteUnlockPayload
    {
        [DataMember(Name = "oriMac", Order = 0)]
        public string OriginMac { get; private set; } = "";

        [DataMember(Name = "username", Order = 1)]
        public string Username { get; private set; }

        [DataMember(Name = "passwd", Order = 2)]
        public string Password { get; private set; }

        internal static string Serialize(string username, string password)
        {
            var payload = new RemoteUnlockPayload { Username = username ?? "", Password = password ?? "" };
            var serializer = new DataContractJsonSerializer(typeof(RemoteUnlockPayload));
            using (var stream = new MemoryStream())
            {
                serializer.WriteObject(stream, payload);
                return Encoding.UTF8.GetString(stream.ToArray());
            }
        }
    }
}
