using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Types;
using BaileysCSharp.Core.Types.Business;
using BaileysCSharp.Core.Types.Media;
using BaileysCSharp.Core.Utils;
using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.Socket
{
    /// <summary>Baileys v7 <c>makeBusinessSocket</c> (business.ts): business profile, cover photo, catalog, collections, orders and products.</summary>
    public abstract class BusinessSocket : MessagesReceiveSocket
    {
        public BusinessSocket([NotNull] SocketConfig config) : base(config)
        {
        }

        // ---------------------------------------------------------------- node builders (business.ts)

        private static BinaryNode BizIq(string type, string xmlns, params BinaryNode[] content) => new()
        {
            tag = "iq",
            attrs = { ["to"] = Constants.S_WHATSAPP_NET, ["type"] = type, ["xmlns"] = xmlns },
            content = content,
        };

        private static BinaryNode BizProfileSet(params BinaryNode[] content) => BizIq("set", "w:biz", new BinaryNode
        {
            tag = "business_profile",
            attrs = { ["v"] = "3", ["mutation_type"] = "delta" },
            content = content,
        });

        private static string DayWire(BusinessDayOfWeek day) => day.ToString().ToLowerInvariant();

        private static string ModeWire(BusinessHoursMode mode) => mode switch
        {
            BusinessHoursMode.SpecificHours => "specific_hours",
            BusinessHoursMode.Open24h => "open_24h",
            BusinessHoursMode.AppointmentOnly => "appointment_only",
            _ => throw new ArgumentOutOfRangeException(nameof(mode)),
        };

        /// <summary>Baileys <c>updateBussinesProfile</c>: the <c>w:biz</c> set iq (only the fields that are set are sent: address, email, description, websites, hours).</summary>
        internal static BinaryNode BuildUpdateBusinessProfileNode(UpdateBusinessProfileProps args)
        {
            var node = new List<BinaryNode>();

            foreach (var (tag, value) in new[] { ("address", args.Address), ("email", args.Email), ("description", args.Description) })
            {
                if (value != null)
                {
                    node.Add(new BinaryNode { tag = tag, content = value });
                }
            }

            if (args.Websites != null)
            {
                node.AddRange(args.Websites.Select(website => new BinaryNode { tag = "website", content = website }));
            }

            if (args.Hours != null)
            {
                node.Add(new BinaryNode
                {
                    tag = "business_hours",
                    attrs = { ["timezone"] = args.Hours.Timezone },
                    content = args.Hours.Days.Select(dayConfig =>
                    {
                        var config = new BinaryNode
                        {
                            tag = "business_hours_config",
                            attrs = { ["day_of_week"] = DayWire(dayConfig.Day), ["mode"] = ModeWire(dayConfig.Mode) },
                        };

                        if (dayConfig.Mode == BusinessHoursMode.SpecificHours)
                        {
                            config.attrs["open_time"] = dayConfig.OpenTimeInMinutes!;
                            config.attrs["close_time"] = dayConfig.CloseTimeInMinutes!;
                        }

                        return config;
                    }).ToArray(),
                });
            }

            return BizProfileSet(node.ToArray());
        }

        /// <summary>Baileys <c>updateCoverPhoto</c>: the iq that registers an uploaded cover photo.</summary>
        internal static BinaryNode BuildUpdateCoverPhotoNode(long fbid, string metaHmac, long ts) => BizProfileSet(new BinaryNode
        {
            tag = "cover_photo",
            attrs = { ["id"] = fbid.ToString(), ["op"] = "update", ["token"] = metaHmac, ["ts"] = ts.ToString() },
        });

        /// <summary>Baileys <c>removeCoverPhoto</c>.</summary>
        internal static BinaryNode BuildRemoveCoverPhotoNode(string id) => BizProfileSet(new BinaryNode
        {
            tag = "cover_photo",
            attrs = { ["op"] = "delete", ["id"] = id },
        });

        private static BinaryNode Text(string tag, string value) => new() { tag = tag, content = Encoding.UTF8.GetBytes(value) };

        /// <summary>Baileys <c>getOrderDetails</c>.</summary>
        internal static BinaryNode BuildGetOrderDetailsNode(string orderId, string tokenBase64)
        {
            var node = BizIq("get", "fb:thrift_iq", new BinaryNode
            {
                tag = "order",
                attrs = { ["op"] = "get", ["id"] = orderId },
                content = new[]
                {
                    new BinaryNode
                    {
                        tag = "image_dimensions",
                        content = new[] { Text("width", "100"), Text("height", "100") },
                    },
                    Text("token", tokenBase64),
                },
            });
            node.attrs["smax_id"] = "5";
            return node;
        }

        /// <summary>Baileys <c>productUpdate</c>/<c>productCreate</c>: <paramref name="tag"/> is <c>product_catalog_edit</c> or <c>product_catalog_add</c>; the product's images must already be uploaded.</summary>
        internal static BinaryNode BuildProductEditNode(string tag, BinaryNode productNode) => BizIq("set", "w:biz:catalog", new BinaryNode
        {
            tag = tag,
            attrs = { ["v"] = "1" },
            content = new[]
            {
                productNode,
                new BinaryNode { tag = "width", content = "100" },
                new BinaryNode { tag = "height", content = "100" },
            },
        });

        /// <summary>Baileys <c>productDelete</c>.</summary>
        internal static BinaryNode BuildProductDeleteNode(IEnumerable<string> productIds) => BizIq("set", "w:biz:catalog", new BinaryNode
        {
            tag = "product_catalog_delete",
            attrs = { ["v"] = "1" },
            content = productIds.Select(id => new BinaryNode { tag = "product", content = new[] { Text("id", id) } }).ToArray(),
        });

        // ---------------------------------------------------------------- operations

        /// <summary>The catalog owner as WA Web addresses it (WAWebGetFormattedCatalogJid): the LID when known.</summary>
        private string CatalogJid(string? jid)
        {
            jid = !string.IsNullOrEmpty(jid) ? jid : !string.IsNullOrEmpty(Creds?.Me?.LID) ? Creds.Me.LID : Creds?.Me?.ID;
            return JidUtils.JidNormalizedUser(jid);
        }

        /// <summary>The MEX variables of <see cref="GetCatalog"/> (WAWebQueryCatalogQuery).</summary>
        internal static Dictionary<string, object?> BuildGetCatalogVariables(string jid, int? limit, string? cursor)
        {
            var catalog = new Dictionary<string, object?>
            {
                ["jid"] = jid,
                ["allow_shop_source"] = "ALLOWSHOPSOURCE_TRUE",
                ["width"] = "100",
                ["height"] = "100",
                ["limit"] = (limit is > 0 ? limit.Value : 10).ToString(System.Globalization.CultureInfo.InvariantCulture),
            };
            if (!string.IsNullOrEmpty(cursor))
            {
                catalog["after"] = cursor;
            }

            return new Dictionary<string, object?> { ["request"] = new Dictionary<string, object?> { ["product_catalog"] = catalog } };
        }

        /// <summary>The MEX variables of <see cref="GetCollections"/> (WAWebQueryProductCollectionsQuery).</summary>
        internal static Dictionary<string, object?> BuildGetCollectionsVariables(string jid, int limit)
        {
            var count = limit.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return new Dictionary<string, object?>
            {
                ["request"] = new Dictionary<string, object?>
                {
                    ["collections"] = new Dictionary<string, object?>
                    {
                        ["biz_jid"] = jid,
                        ["collection_limit"] = count,
                        ["item_limit"] = count,
                        ["width"] = "100",
                        ["height"] = "100",
                    },
                },
            };
        }

        /// <summary>Baileys <c>updateBussinesProfile</c>: sends the changed profile fields and returns the server result.</summary>
        public async Task<BinaryNode> UpdateBusinessProfile(UpdateBusinessProfileProps args)
        {
            return await Query(BuildUpdateBusinessProfileNode(args)).ConfigureAwait(false);
        }

        /// <summary>Baileys <c>updateCoverPhoto</c>: uploads the (unencrypted) photo as <c>biz-cover-photo</c>, registers it and returns its fbid.</summary>
        public async Task<long> UpdateCoverPhoto(byte[] photo)
        {
            var sha256B64 = Convert.ToBase64String(SHA256.HashData(photo));

            var uploaded = await WaUploadToServer(new MemoryStream(photo), new MediaUploadOptions
            {
                FileEncSha256B64 = sha256B64,
                MediaType = "biz-cover-photo",
            }).ConfigureAwait(false);

            if (uploaded?.Fbid == null || uploaded.MetaHmac == null || uploaded.Ts == null)
            {
                throw new Boom("Cover photo upload did not return fbid / meta_hmac / ts", new BoomData(500));
            }

            await Query(BuildUpdateCoverPhotoNode(uploaded.Fbid.Value, uploaded.MetaHmac, uploaded.Ts.Value)).ConfigureAwait(false);
            return uploaded.Fbid.Value;
        }

        /// <summary><see cref="UpdateCoverPhoto(byte[])"/> reading the photo from a stream.</summary>
        public async Task<long> UpdateCoverPhoto(Stream photo)
        {
            using var ms = new MemoryStream();
            await photo.CopyToAsync(ms).ConfigureAwait(false);
            return await UpdateCoverPhoto(ms.ToArray()).ConfigureAwait(false);
        }

        /// <summary>Baileys <c>removeCoverPhoto</c>.</summary>
        public async Task<BinaryNode> RemoveCoverPhoto(string id)
        {
            return await Query(BuildRemoveCoverPhotoNode(id)).ConfigureAwait(false);
        }

        /// <summary>
        /// Baileys <c>getCatalog</c> (own catalog when no jid is given): the GraphQL query WA Web uses (WAWebQueryCatalogQuery).
        /// The server no longer answers the old <c>w:biz:catalog</c> IQ, so it timed out (#3081).
        /// </summary>
        public async Task<CatalogResult> GetCatalog(GetCatalogOptions? options = null)
        {
            options ??= new GetCatalogOptions();
            var response = await ExecuteWMexQuery<System.Text.Json.JsonElement?>(
                BuildGetCatalogVariables(CatalogJid(options.Jid), options.Limit, options.Cursor),
                QueryIds.CATALOG, XWAPaths.xwa_product_catalog_get_product_catalog).ConfigureAwait(false);
            return BusinessUtils.ParseCatalogGraphQL(response);
        }

        /// <summary>Baileys <c>getCollections</c> (own collections when no jid is given; default limit 51).</summary>
        public async Task<CollectionsResult> GetCollections(string? jid = null, int limit = 51)
        {
            var response = await ExecuteWMexQuery<System.Text.Json.JsonElement?>(
                BuildGetCollectionsVariables(CatalogJid(jid), limit),
                QueryIds.CATALOG_COLLECTIONS, XWAPaths.xwa_product_catalog_get_collections).ConfigureAwait(false);
            return BusinessUtils.ParseCollectionsGraphQL(response);
        }

        /// <summary>Baileys <c>getOrderDetails</c>.</summary>
        public async Task<OrderDetails> GetOrderDetails(string orderId, string tokenBase64)
        {
            var result = await Query(BuildGetOrderDetailsNode(orderId, tokenBase64)).ConfigureAwait(false);
            return BusinessUtils.ParseOrderDetailsNode(result);
        }

        private static Product ParseProductResult(BinaryNode result, string wrapperTag)
        {
            var wrapper = GetBinaryNodeChild(result, wrapperTag);
            var productNode = GetBinaryNodeChild(wrapper, "product") ?? throw new Boom($"Invalid {wrapperTag} response: missing <product> node", new BoomData(500) { Payload = result });
            return BusinessUtils.ParseProductNode(productNode);
        }

        /// <summary>Baileys <c>productUpdate</c>: uploads the images that are not on WhatsApp yet, then edits the product.</summary>
        public async Task<Product> ProductUpdate(string productId, ProductUpdate update)
        {
            var uploaded = await BusinessUtils.UploadingNecessaryImagesOfProduct(update, (s, o) => WaUploadToServer(s, o)).ConfigureAwait(false);
            var editNode = BusinessUtils.ToProductNode(productId, uploaded);
            var result = await Query(BuildProductEditNode("product_catalog_edit", editNode)).ConfigureAwait(false);
            return ParseProductResult(result, "product_catalog_edit");
        }

        /// <summary>Baileys <c>productCreate</c>: <c>IsHidden</c> defaults to false (set on <paramref name="create"/> like Baileys does).</summary>
        public async Task<Product> ProductCreate(ProductCreate create)
        {
            create.IsHidden = create.IsHidden == true;
            var uploaded = await BusinessUtils.UploadingNecessaryImagesOfProduct(create, (s, o) => WaUploadToServer(s, o)).ConfigureAwait(false);
            var createNode = BusinessUtils.ToProductNode(null, uploaded);
            var result = await Query(BuildProductEditNode("product_catalog_add", createNode)).ConfigureAwait(false);
            return ParseProductResult(result, "product_catalog_add");
        }

        /// <summary>Baileys <c>productDelete</c>: the number of products the server deleted.</summary>
        public async Task<ProductDeleteResult> ProductDelete(IEnumerable<string> productIds)
        {
            var result = await Query(BuildProductDeleteNode(productIds)).ConfigureAwait(false);
            var node = GetBinaryNodeChild(result, "product_catalog_delete");
            return new ProductDeleteResult { Deleted = int.TryParse(node?.getattr("deleted_count"), out var n) ? n : 0 };
        }
    }
}
