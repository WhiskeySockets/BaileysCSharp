using BaileysCSharp.Core.WABinary;
using BaileysCSharp.Core.WAUSync.Protocols;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.WAUSync
{
    /// <summary>One user of a parsed usync result: its id plus the value every protocol produced for it.</summary>
    public sealed class USyncQueryResultItem
    {
        public USyncQueryResultItem(string id, IReadOnlyDictionary<string, object> values)
        {
            Id = id;
            Values = values;
        }

        public string Id { get; }

        /// <summary>Parsed protocol values by protocol name ("contact", "devices", "status", "disappearing_mode", "lid", "username", "bot").</summary>
        public IReadOnlyDictionary<string, object> Values { get; }

        public T? Get<T>(string protocol) where T : class => Values.TryGetValue(protocol, out var v) ? v as T : null;

        /// <summary>Contact protocol: true when the number is on WhatsApp. Null when the protocol was not part of the query.</summary>
        public bool? Contact => Values.TryGetValue("contact", out var v) && v is bool b ? b : null;

        public DeviceInfo? Devices => Get<DeviceInfo>("devices");
        public StatusData? Status => Get<StatusData>("status");
        public DisappearingModeData? DisappearingMode => Get<DisappearingModeData>("disappearing_mode");
        public string? Lid => Get<string>("lid");
        public string? Username => Get<string>("username");
        public BotProfileInfo? Bot => Get<BotProfileInfo>("bot");
    }

    /// <summary>Baileys <c>USyncQueryResult</c>.</summary>
    public sealed class USyncQueryResult
    {
        public List<USyncQueryResultItem> List { get; } = new();
        public List<USyncQueryResultItem> SideList { get; } = new();
    }

    /// <summary>Baileys <c>USyncQuery</c>: builder for a usync IQ (see <c>BaseSocket.ExecuteUSyncQueryAsync</c>) and parser of its result.</summary>
    public sealed class USyncQuery
    {
        public List<IUSyncQueryProtocol> Protocols { get; } = new();
        public List<USyncUser> Users { get; } = new();
        public string Context { get; private set; } = "interactive";
        public string Mode { get; private set; } = "query";

        public USyncQuery WithMode(string mode) { Mode = mode; return this; }
        public USyncQuery WithContext(string context) { Context = context; return this; }
        public USyncQuery WithUser(USyncUser user) { Users.Add(user); return this; }

        public USyncQuery WithDeviceProtocol() { Protocols.Add(new USyncDeviceProtocol()); return this; }
        public USyncQuery WithContactProtocol() { Protocols.Add(new USyncContactProtocol()); return this; }
        public USyncQuery WithStatusProtocol() { Protocols.Add(new USyncStatusProtocol()); return this; }
        public USyncQuery WithDisappearingModeProtocol() { Protocols.Add(new USyncDisappearingModeProtocol()); return this; }
        public USyncQuery WithBotProfileProtocol() { Protocols.Add(new USyncBotProfileProtocol()); return this; }
        public USyncQuery WithLidProtocol() { Protocols.Add(new USyncLidProtocol()); return this; }
        public USyncQuery WithUsernameProtocol() { Protocols.Add(new USyncUsernameProtocol()); return this; }

        /// <summary>
        /// The <c>iq</c> node of <c>executeUSyncQuery</c> (socket.ts). <paramref name="sid"/> is the generated message tag. Throws when no protocol was added.
        /// </summary>
        public BinaryNode BuildIq(string sid)
        {
            if (Protocols.Count == 0)
            {
                throw new Exceptions.Boom("USyncQuery must have at least one protocol");
            }

            var userNodes = Users.Select(user =>
            {
                var node = new BinaryNode("user")
                {
                    content = Protocols.Select(p => p.GetUserElement(user)).Where(n => n != null).Select(n => n!).ToArray()
                };
                if (string.IsNullOrEmpty(user.Phone) && user.Id != null)
                {
                    node.attrs["jid"] = user.Id;
                }
                return node;
            }).ToArray();

            var queryNode = new BinaryNode("query") { content = Protocols.Select(p => p.GetQueryElement()).ToArray() };
            var listNode = new BinaryNode("list") { content = userNodes };

            return new BinaryNode("iq")
            {
                attrs =
                {
                    ["to"] = "s.whatsapp.net",
                    ["type"] = "get",
                    ["xmlns"] = "usync"
                },
                content = new[]
                {
                    new BinaryNode("usync")
                    {
                        attrs =
                        {
                            ["context"] = Context,
                            ["mode"] = Mode,
                            ["sid"] = sid,
                            ["last"] = "true",
                            ["index"] = "0"
                        },
                        content = new[] { queryNode, listNode }
                    }
                }
            };
        }

        /// <summary>Baileys <c>parseUSyncQueryResult</c>: null unless the IQ result has <c>type="result"</c>. Parser errors (error children) throw.</summary>
        public USyncQueryResult? ParseResult(BinaryNode? result)
        {
            if (result?.getattr("type") != "result")
            {
                return null;
            }

            var protocolMap = Protocols.GroupBy(p => p.Name).ToDictionary(g => g.Key, g => g.Last());
            var queryResult = new USyncQueryResult();

            var usyncNode = GetBinaryNodeChild(result, "usync");
            var listNode = usyncNode != null ? GetBinaryNodeChild(usyncNode, "list") : null;

            if (listNode?.content is BinaryNode[] users)
            {
                foreach (var userNode in users)
                {
                    var id = userNode.getattr("jid");
                    if (string.IsNullOrEmpty(id))
                    {
                        continue;
                    }

                    var data = new Dictionary<string, object>();
                    if (userNode.content is BinaryNode[] children)
                    {
                        foreach (var child in children)
                        {
                            if (protocolMap.TryGetValue(child.tag, out var protocol))
                            {
                                var value = protocol.Parse(child);
                                if (value != null)
                                {
                                    data[child.tag] = value;
                                }
                            }
                        }
                    }
                    queryResult.List.Add(new USyncQueryResultItem(id, data));
                }
            }

            return queryResult;
        }
    }
}
