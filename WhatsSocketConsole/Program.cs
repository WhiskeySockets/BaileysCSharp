using Proto;
using QRCoder;
using System.Buffers;
using System.Diagnostics;
using BaileysCSharp.Core.Auth;
using BaileysCSharp.Core.Events;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Logging;
using BaileysCSharp.Core.Socket;
using BaileysCSharp.Core.Store;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Chats;
using BaileysCSharp.Core.Types.Messages;
using BaileysCSharp.Core.Types.Sending.Media;
using BaileysCSharp.Core.Types.Sending.NonMedia;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.Utils.Extensions;
using System.Text.Json;
using System.Text;

namespace WhatsSocketConsole
{
    internal class Program
    {

        static List<WebMessageInfo> messages = new List<WebMessageInfo>();
        static WASocket socket;
        public static object locker = new object();

        private const string SessionName = "56514245845745060";

        // Opened once in Main: the auth folder is converted from the old layout on first open (a backup is taken first),
        // and the same creds/keys/store are shared by every socket the supervisor creates.
        static MultiFileAuthState authState = null!;
        static LiteDbStore store = null!;

        static void Main(string[] args)
        {
            var folder = Path.Combine(AppContext.BaseDirectory, SessionName);
            var logger = new DefaultLogger { Level = LogLevel.Raw };
            authState = MultiFileAuthState.OpenAsync(folder, logger).GetAwaiter().GetResult();
            store = new LiteDbStore(folder, logger);

            // A WASocket is single-use: the supervisor creates a new one for every connection (creds.json is re-read each time,
            // so the credentials written after pairing are picked up by the automatic restart) and reconnects with backoff.
            var supervisor = new WASocketSupervisor(CreateSocket);
            supervisor.SocketCreated += socketCreated =>
            {
                // handlers belong to this socket only; they do not accumulate across reconnects
                socket = socketCreated;
                authState.AttachTo(socketCreated.EV); // saves creds.json on every creds update
                store.Bind(socketCreated.EV);
                socketCreated.EV.Connection.Update += Connection_Update;
                socketCreated.EV.Message.Upsert += Message_Upsert;
                socketCreated.EV.MessageHistory.Set += MessageHistory_Set;
                socketCreated.EV.Presence.Update += Presence_Update;
                return Task.CompletedTask;
            };

            using var cts = new CancellationTokenSource();
            var run = supervisor.RunAsync(cts.Token);

            Console.ReadLine();

            cts.Cancel();
            run.GetAwaiter().GetResult();

            authState.DisposeAsync().AsTask().GetAwaiter().GetResult(); // flushes the last creds update
            store.Dispose();
        }

        private static WASocket CreateSocket()
        {
            var config = new SocketConfig()
            {
                SessionName = SessionName,
                Logger = new DefaultLogger { Level = LogLevel.Raw },
                Auth = authState.State,
                GetMessage = (key, ct) => store.GetMessageAsync(key, ct),
                CachedGroupMetadata = (jid, ct) => store.GetGroupMetadataAsync(jid, ct),
                StateReader = store,
            };

            return new WASocket(config);
        }

        private static void Presence_Update(object? sender, PresenceModel e)
        {
            Console.WriteLine(JsonSerializer.Serialize(e));
        }

        private static void MessageHistory_Set(object? sender, MessageHistoryModel[] e)
        {
            messages.AddRange(e[0].Messages);
            var jsons = messages.Select(x => x.ToJson()).ToArray();
            var array = $"[\n{string.Join(",", jsons)}\n]";
            Debug.WriteLine(array);
        }

        private static async void Message_Upsert(object? sender, MessageEventModel e)
        {
            try
            {
                await HandleMessageUpsert(e);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"error handling message upsert: {ex.Message}");
            }
        }

        private static void PrintMessageLines(MessageEventModel e)
        {
            var tag = e.Type == MessageEventType.Notify ? "[notify]" : "[append]";
            foreach (var msg in e.Messages)
            {
                var from = msg.Key?.RemoteJid ?? "?";
                if (!string.IsNullOrEmpty(msg.Key?.Participant))
                    from += $" / {msg.Key!.Participant}";
                if (!string.IsNullOrEmpty(msg.PushName))
                    from += $" ({msg.PushName})";
                Console.WriteLine($"{tag} {from} fromMe={msg.Key?.FromMe == true} {DescribeMessage(msg.Message)}");
            }
        }

        private static string DescribeMessage(Message? message)
        {
            if (message == null)
                return "<no message>";

            string? text = null;
            if (!string.IsNullOrEmpty(message.Conversation))
                text = message.Conversation;
            else if (!string.IsNullOrEmpty(message.ExtendedTextMessage?.Text))
                text = message.ExtendedTextMessage.Text;

            if (text == null)
            {
                if (message.ProtocolMessage != null)
                    return $"protocolMessage:{message.ProtocolMessage.Type}";

                var field = Message.Descriptor.Fields.InFieldNumberOrder()
                    .Where(f => f.Accessor.HasValue(message))
                    .OrderBy(f => f.Name is "messageContextInfo" or "senderKeyDistributionMessage" ? 1 : 0)
                    .FirstOrDefault();
                return field?.Name ?? "<empty>";
            }

            text = text.Replace("\r", " ").Replace("\n", " ");
            return text.Length > 120 ? text.Substring(0, 120) + "..." : text;
        }

        private static async Task HandleMessageUpsert(MessageEventModel e)
        {
            if (e.Type == MessageEventType.Notify || e.Type == MessageEventType.Append)
                PrintMessageLines(e);

            //offline messages synced
            if (e.Type == MessageEventType.Append)
            {

            }

            //new messages
            if (e.Type == MessageEventType.Notify)
            {
                foreach (var msg in e.Messages)
                {
                    if (msg.Message == null)
                        continue;

                    if (msg.Message.ImageMessage != null)
                    {
                        var result = await socket.DownloadMediaMessage(msg.Message);
                    }

                    if (msg.Message.DocumentMessage != null)
                    {
                        var result = await socket.DownloadMediaMessage(msg.Message);
                        File.WriteAllBytes(result.FileName, result.Data);
                    }

                    if (msg.Message.AudioMessage != null)
                    {
                        var result = await socket.DownloadMediaMessage(msg.Message);
                        File.WriteAllBytes($"audio.{MimeTypeUtils.GetExtension(result.MimeType)}", result.Data);
                    }
                    if (msg.Message.VideoMessage != null)
                    {
                        var result = await socket.DownloadMediaMessage(msg.Message);
                        File.WriteAllBytes($"video.{MimeTypeUtils.GetExtension(result.MimeType)}", result.Data);
                    }
                    if (msg.Message.StickerMessage != null)
                    {
                        var result = await socket.DownloadMediaMessage(msg.Message);
                        File.WriteAllBytes($"sticker.{MimeTypeUtils.GetExtension(result.MimeType)}", result.Data);
                    }


                    if (msg.Key.FromMe == false && (
                        (msg.Message.ExtendedTextMessage != null && msg.Message.ExtendedTextMessage.Text == "runtests")
                        ||
                        (msg.Message.Conversation != null && msg.Message.Conversation == "runtests")
                        )
                        )
                    {
                        var jid = JidUtils.JidDecode(msg.Key.Id);
                        // send a simple text!
                        var standard = await socket.SendMessage(msg.Key.RemoteJid, new TextMessageContent()
                        {
                            Text = "Hi there from C#",
                        });

                        ////send a reply message
                        //var quoted = await socket.SendMessage(msg.Key.RemoteJid,
                        //    new TextMessageContent() { Text = "Hi this is a C# reply" },
                        //    new MessageGenerationOptionsFromContent()
                        //    {
                        //        Quoted = msg
                        //    });
                        //
                        //
                        //// send a mentions message
                        //var mentioned = await socket.SendMessage(msg.Key.RemoteJid, new TextMessageContent()
                        //{
                        //    Text = $"Hi @{jid.User} from C# with mention",
                        //    Mentions = [msg.Key.RemoteJid]
                        //});
                        //
                        //// send a contact!
                        //var contact = await socket.SendMessage(msg.Key.RemoteJid, new ContactMessageContent()
                        //{
                        //    Contact = new ContactShareModel()
                        //    {
                        //        ContactNumber = jid.User,
                        //        FullName = $"{msg.PushName}",
                        //        Organization = ""
                        //    }
                        //});
                        //
                        //// send a location! //48.858221124792756, 2.294466243303683
                        //var location = await socket.SendMessage(msg.Key.RemoteJid, new LocationMessageContent()
                        //{
                        //    Location = new Message.Types.LocationMessage()
                        //    {
                        //        DegreesLongitude = 48.858221124792756,
                        //        DegreesLatitude = 2.294466243303683,
                        //    }
                        //});
                        //
                        ////react
                        //var react = await socket.SendMessage(msg.Key.RemoteJid, new ReactMessageContent()
                        //{
                        //    Key = msg.Key,
                        //    ReactText = "💖"
                        //});
                        //
                        //// Sending image
                        var imageMessage = await socket.SendMessage(msg.Key.RemoteJid, new ImageMessageContent()
                        {
                            Image = File.Open($"{Directory.GetCurrentDirectory()}\\Media\\cat.jpeg", FileMode.Open),
                            Caption = "Cat.jpeg"
                        });

                        // send an audio file
                        var audioMessage = await socket.SendMessage(msg.Key.RemoteJid, new AudioMessageContent()
                        {
                            Audio = File.Open($"{Directory.GetCurrentDirectory()}\\Media\\sonata.mp3", FileMode.Open),
                        });

                        // send an audio file
                        var videoMessage = await socket.SendMessage(msg.Key.RemoteJid, new VideoMessageContent()
                        {
                            Video = File.Open($"{Directory.GetCurrentDirectory()}\\Media\\ma_gif.mp4", FileMode.Open),
                            GifPlayback = true
                        });

                        // send a document file
                        var documentMessage = await socket.SendMessage(msg.Key.RemoteJid, new DocumentMessageContent()
                        {
                            Document = File.Open($"{Directory.GetCurrentDirectory()}\\Media\\file.pdf", FileMode.Open),
                            Mimetype = "application/pdf",
                            FileName = "proposal.pdf",
                        });



                        //var group = await socket.GroupCreate("Test", [chatId]);
                        //await socket.GroupUpdateSubject(groupId, "Subject Nice");
                        //await socket.GroupUpdateDescription(groupId, "Description Nice");


                        // send a simple text!
                        //var standard = await socket.SendMessage(groupId, new TextMessageContent()
                        //{
                        //    Text = "Hi there from C#"
                        //});


                        //var groupId = "@g.us";
                        //var chatId = "@s.whatsapp.net";
                        //var chatId2 = "@s.whatsapp.net";

                        //await socket.GroupSettingUpdate(groupId, GroupSetting.Not_Announcement);

                        //await socket.GroupMemberAddMode(groupId, MemberAddMode.All_Member_Add); 

                        //await socket.GroupParticipantsUpdate(groupId, [chatId2], ParticipantAction.Promote);
                        //await socket.GroupParticipantsUpdate(groupId, [chatId2], ParticipantAction.Demote);

                        //var result = await socket.GroupInviteCode(groupId);
                        //var result = await socket.GroupGetInviteInfo("EzZfmQJDoyY7VPklVxVV9l");
                    }


                    messages.Add(msg);
                }
            }
        }

        private static async void Connection_Update(object? sender, ConnectionState e)
        {
            try
            {
                await HandleConnectionUpdate(e);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"error handling connection update: {ex.Message}");
            }
        }

        private static async Task HandleConnectionUpdate(ConnectionState e)
        {
            var connection = e;
            Debug.WriteLine(JsonSerializer.Serialize(connection));
            if (connection.QR != null)
            {
                QRCodeGenerator QrGenerator = new QRCodeGenerator();
                QRCodeData QrCodeInfo = QrGenerator.CreateQrCode(connection.QR, QRCodeGenerator.ECCLevel.Q);
                AsciiQRCode qrCode = new AsciiQRCode(QrCodeInfo);
                var data = qrCode.GetGraphic(1);
                Console.WriteLine(data);
            }
            if (connection.Connection == WAConnectionState.Close)
            {
                // reconnecting is the supervisor's job (new socket per connection)
                if (connection.LastDisconnect?.Error is Boom boom && boom.Data?.StatusCode == (int)DisconnectReason.LoggedOut)
                {
                    Console.WriteLine("You are logged out");
                }
            }


            if (connection.Connection == WAConnectionState.Open)
            {

                //var mentioned = await socket.SendMessage("27797798179@s.whatsapp.net ", new TextMessageContent()
                //{
                //    Text = $"Hi this is a button",
                //    //Buttons = [
                //    //
                //    //    new Message.Types.ButtonsMessage.Types.Button()
                //    //    {
                //    //        ButtonId = "btn1",
                //    //        ButtonText = new Message.Types.ButtonsMessage.Types.Button.Types.ButtonText()
                //    //        {
                //    //            DisplayText = "Test 1"
                //    //        },
                //    //        Type = Message.Types.ButtonsMessage.Types.Button.Types.Type.Response
                //    //    }
                //    //]
                //});

                var result = await socket.QueryRecommendedNewsletters();
                //var onWhatsApp = await socket.OnWhatsApp("+27797798179", "+15558889234");

                //var count = onWhatsApp.Length;
                //var letter = result.Result[0];
                //await socket.NewsletterFollow(letter.Id);
                //await socket.NewsletterMute(letter.Id);
                //await socket.NewsletterUnMute(letter.Id);
                //await socket.NewsletterUnFollow(letter.Id);




                //await socket.AcceptTOSNotice();
                //var nl = await socket.NewsletterCreate("Test Newsletter");
                //await socket.NewsletterUpdateName(nl.Id, "Newsletter Name");
                //await socket.NewsletterUpdateDescription(nl.Id, "Newsletter Description");
                //var admin = await socket.NewsletterAdminCount(nl.Id);

                //var info = await socket.NewsletterMetadata("120363184364170818@newsletter", BaileysCSharp.Core.Signal.LibSignal.Newsletters.NewsletterMetaDataType.JID);



                //var snd = await socket.SendNewsletterMessage("120363285541953068@newsletter", new NewsletterTextMessage()
                //{
                //    Text = "Hello Channel"
                //});

                //await socket.NewsletterDelete(nl.Id);
                //var imageMessage = await socket.SendMessage(nl.Id, new ImageMessageContent()
                //{
                //    Image = File.Open($"{Directory.GetCurrentDirectory()}\\Media\\icon.png", FileMode.Open),
                //    Caption = "Cat.jpeg"
                //});

                //Thread.Sleep(10000);
                //await socket.NewsletterDelete(nl.Id);

                //var standard = await socket.SendMessage("27797798179@s.whatsapp.net", new TextMessageContent()
                //{
                //    Text = "Hi there from C#",
                //});

            }
        }

    }
}
