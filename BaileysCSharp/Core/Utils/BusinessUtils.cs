using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BaileysCSharp.Core.Exceptions;
using BaileysCSharp.Core.Types.Business;
using BaileysCSharp.Core.Types.Media;
using BaileysCSharp.Core.WABinary;
using static BaileysCSharp.Core.Utils.GenericUtils;

namespace BaileysCSharp.Core.Utils
{
    /// <summary>Baileys v7 Utils/business.ts (catalog / collection / order / product parsing and the product image upload) plus the business profile parsing of chats.ts.</summary>
    public static class BusinessUtils
    {
        /// <summary>The media upload function used by the product image upload (Baileys <c>WAMediaUploadFunction</c>).</summary>
        public delegate Task<MediaUploadResult?> UploadToServer(MemoryStream stream, MediaUploadOptions options);

        /// <summary>Baileys <c>getBinaryNodeChildString</c>: the text of a child whose content is a buffer or a string, otherwise null (also for a missing node).</summary>
        internal static string? ChildString(BinaryNode? node, string tag)
        {
            var content = GetBinaryNodeChild(node, tag)?.content;
            return content switch
            {
                byte[] buffer => Encoding.UTF8.GetString(buffer),
                string s => s,
                _ => null,
            };
        }

        /// <summary>Baileys <c>node.content?.toString()</c> of a (possibly missing) node.</summary>
        internal static string? ContentString(BinaryNode? node) => node?.content switch
        {
            byte[] buffer => Encoding.UTF8.GetString(buffer),
            string s => s,
            _ => null,
        };

        /// <summary>JS <c>+string</c> for the numeric fields (missing or unparsable values become 0 instead of NaN).</summary>
        private static decimal ToNumber(string? value) =>
            decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : 0m;

        /// <summary>JS <c>number.toString()</c>: invariant, no trailing zeros.</summary>
        internal static string FormatNumber(decimal value) => (value / 1.0000000000000000000000000000m).ToString(CultureInfo.InvariantCulture);

        /// <summary>Baileys <c>parseCatalogNode</c>.</summary>
        public static CatalogResult ParseCatalogNode(BinaryNode node)
        {
            var catalogNode = GetBinaryNodeChild(node, "product_catalog");
            var products = GetBinaryNodeChildren(catalogNode, "product").Select(ParseProductNode).ToList();
            var paging = GetBinaryNodeChild(catalogNode, "paging");

            return new CatalogResult
            {
                Products = products,
                NextPageCursor = paging != null ? ChildString(paging, "after") : null,
            };
        }

        // ---------------------------------------------------------------- GraphQL catalog responses (#3081)

        private static JsonElement? Prop(JsonElement? element, string name) =>
            element is { ValueKind: JsonValueKind.Object } e && e.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null && value.ValueKind != JsonValueKind.Undefined
                ? value
                : null;

        private static string? Str(JsonElement? element, string name) => Prop(element, name) is { } v
            ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString()
            : null;

        private static bool IsTrue(JsonElement? element, string name) =>
            Prop(element, name) is { } v && (v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.String && v.GetString() == "true"));

        /// <summary>Baileys <c>parseProductGraphQL</c> (WAWebBizParseProductGraphql): a product as the catalog GraphQL queries return it.</summary>
        public static Product ParseProductGraphQL(JsonElement product)
        {
            JsonElement? p = product;
            JsonElement? image = null;
            if (Prop(Prop(p, "media"), "images") is { ValueKind: JsonValueKind.Array } images && images.GetArrayLength() > 0)
            {
                image = images[0];
            }

            return new Product
            {
                Id = Str(p, "id") ?? "",
                ImageUrls = new Dictionary<string, string?>
                {
                    ["requested"] = Str(image, "request_image_url") ?? "",
                    ["original"] = Str(image, "original_image_url") ?? "",
                },
                ReviewStatus = new Dictionary<string, string?> { ["whatsapp"] = Str(Prop(p, "status_info"), "status") ?? "" },
                Availability = "in stock",
                Name = Str(p, "name") ?? "",
                RetailerId = Str(p, "retailer_id"),
                Url = Str(p, "url"),
                Description = Str(p, "description") ?? "",
                Price = ToNumber(Str(p, "price")),
                Currency = Str(p, "currency") ?? "",
                IsHidden = IsTrue(p, "is_hidden"),
            };
        }

        /// <summary>Baileys <c>parseCatalogGraphQL</c>: the <c>xwa_product_catalog_get_product_catalog</c> result.</summary>
        public static CatalogResult ParseCatalogGraphQL(JsonElement? response)
        {
            var catalog = Prop(response, "product_catalog");
            var products = new List<Product>();
            if (Prop(catalog, "products") is { ValueKind: JsonValueKind.Array } array)
            {
                products.AddRange(array.EnumerateArray().Select(ParseProductGraphQL));
            }

            var after = Str(Prop(catalog, "paging"), "after");
            return new CatalogResult { Products = products, NextPageCursor = string.IsNullOrEmpty(after) ? null : after };
        }

        /// <summary>Baileys <c>parseCollectionsGraphQL</c>: the <c>xwa_product_catalog_get_collections</c> result.</summary>
        public static CollectionsResult ParseCollectionsGraphQL(JsonElement? response)
        {
            var result = new CollectionsResult();
            if (Prop(response, "collections") is { ValueKind: JsonValueKind.Array } array)
            {
                foreach (var collection in array.EnumerateArray())
                {
                    JsonElement? c = collection;
                    var products = new List<Product>();
                    if (Prop(c, "products") is { ValueKind: JsonValueKind.Array } items)
                    {
                        products.AddRange(items.EnumerateArray().Select(ParseProductGraphQL));
                    }

                    var statusInfo = Prop(c, "status_info");
                    result.Collections.Add(new CatalogCollection
                    {
                        Id = Str(c, "id"),
                        Name = Str(c, "name") ?? "",
                        Products = products,
                        Status = new CatalogStatus { Status = Str(statusInfo, "status") ?? "", CanAppeal = IsTrue(statusInfo, "can_appeal") },
                    });
                }
            }

            return result;
        }

        /// <summary>Baileys <c>parseCollectionsNode</c>.</summary>
        public static CollectionsResult ParseCollectionsNode(BinaryNode node)
        {
            var collectionsNode = GetBinaryNodeChild(node, "collections");
            var collections = GetBinaryNodeChildren(collectionsNode, "collection").Select(collectionNode => new CatalogCollection
            {
                Id = ChildString(collectionNode, "id"),
                Name = ChildString(collectionNode, "name"),
                Products = GetBinaryNodeChildren(collectionNode, "product").Select(ParseProductNode).ToList(),
                Status = ParseStatusInfo(collectionNode),
            }).ToList();

            return new CollectionsResult { Collections = collections };
        }

        /// <summary>Baileys <c>parseOrderDetailsNode</c>.</summary>
        public static OrderDetails ParseOrderDetailsNode(BinaryNode node)
        {
            var orderNode = GetBinaryNodeChild(node, "order");
            var products = GetBinaryNodeChildren(orderNode, "product").Select(productNode =>
            {
                var imageNode = GetBinaryNodeChild(productNode, "image");
                return new OrderProduct
                {
                    Id = ChildString(productNode, "id"),
                    Name = ChildString(productNode, "name"),
                    ImageUrl = ChildString(imageNode, "url"),
                    Price = ToNumber(ChildString(productNode, "price")),
                    Currency = ChildString(productNode, "currency"),
                    Quantity = ToNumber(ChildString(productNode, "quantity")),
                };
            }).ToList();

            var priceNode = GetBinaryNodeChild(orderNode, "price");

            return new OrderDetails
            {
                Price = new OrderPrice
                {
                    Total = ToNumber(ChildString(priceNode, "total")),
                    Currency = ChildString(priceNode, "currency"),
                },
                Products = products,
            };
        }

        /// <summary>
        /// Baileys <c>toProductNode</c>: <paramref name="productId"/> is null for a create. A <see cref="ProductCreate"/> always carries the origin
        /// country (Baileys <c>'originCountryCode' in product</c>); a <see cref="ProductUpdate"/> never does. Images must already be uploaded (have a url).
        /// </summary>
        public static BinaryNode ToProductNode(string? productId, ProductUpdate product)
        {
            var attrs = new Dictionary<string, string>();
            var content = new List<BinaryNode>();

            if (productId != null)
            {
                content.Add(new BinaryNode { tag = "id", content = Encoding.UTF8.GetBytes(productId) });
            }

            if (product.Name != null)
            {
                content.Add(new BinaryNode { tag = "name", content = Encoding.UTF8.GetBytes(product.Name) });
            }

            if (product.Description != null)
            {
                content.Add(new BinaryNode { tag = "description", content = Encoding.UTF8.GetBytes(product.Description) });
            }

            if (product.RetailerId != null)
            {
                content.Add(new BinaryNode { tag = "retailer_id", content = Encoding.UTF8.GetBytes(product.RetailerId) });
            }

            if (product.Images is { Count: > 0 })
            {
                content.Add(new BinaryNode
                {
                    tag = "media",
                    content = product.Images.Select(img =>
                    {
                        if (img.Url == null)
                        {
                            throw new Boom("Expected img for product to already be uploaded", new BoomData(400));
                        }

                        return new BinaryNode
                        {
                            tag = "image",
                            content = new[]
                            {
                                new BinaryNode { tag = "url", content = Encoding.UTF8.GetBytes(img.Url) }
                            },
                        };
                    }).ToArray(),
                });
            }

            if (product.Price != null)
            {
                content.Add(new BinaryNode { tag = "price", content = Encoding.UTF8.GetBytes(FormatNumber(product.Price.Value)) });
            }

            if (product.Currency != null)
            {
                content.Add(new BinaryNode { tag = "currency", content = Encoding.UTF8.GetBytes(product.Currency) });
            }

            if (product is ProductCreate create)
            {
                if (create.OriginCountryCode == null)
                {
                    attrs["compliance_category"] = "COUNTRY_ORIGIN_EXEMPT";
                }
                else
                {
                    content.Add(new BinaryNode
                    {
                        tag = "compliance_info",
                        content = new[]
                        {
                            new BinaryNode { tag = "country_code_origin", content = Encoding.UTF8.GetBytes(create.OriginCountryCode) }
                        },
                    });
                }
            }

            if (product.IsHidden != null)
            {
                attrs["is_hidden"] = product.IsHidden.Value ? "true" : "false";
            }

            return new BinaryNode { tag = "product", attrs = attrs, content = content.ToArray() };
        }

        /// <summary>Baileys <c>parseProductNode</c>.</summary>
        public static Product ParseProductNode(BinaryNode productNode)
        {
            var isHidden = productNode.getattr("is_hidden") == "true";
            var mediaNode = GetBinaryNodeChild(productNode, "media");
            var statusInfoNode = GetBinaryNodeChild(productNode, "status_info");

            return new Product
            {
                Id = ChildString(productNode, "id") ?? "",
                ImageUrls = ParseImageUrls(mediaNode),
                ReviewStatus = new Dictionary<string, string?> { ["whatsapp"] = ChildString(statusInfoNode, "status") },
                Availability = "in stock",
                Name = ChildString(productNode, "name"),
                RetailerId = ChildString(productNode, "retailer_id"),
                Url = ChildString(productNode, "url"),
                Description = ChildString(productNode, "description"),
                Price = ToNumber(ChildString(productNode, "price")),
                Currency = ChildString(productNode, "currency"),
                IsHidden = isHidden,
            };
        }

        /// <summary>Baileys <c>uploadingNecessaryImagesOfProduct</c>: returns a copy of the product whose images are all uploaded (url only).</summary>
        public static async Task<T> UploadingNecessaryImagesOfProduct<T>(T product, UploadToServer uploadToServer, ulong timeoutMs = 30_000) where T : ProductUpdate
        {
            ProductUpdate copy = product is ProductCreate c ? new ProductCreate { OriginCountryCode = c.OriginCountryCode } : new ProductUpdate();
            copy.Name = product.Name;
            copy.RetailerId = product.RetailerId;
            copy.Url = product.Url;
            copy.Description = product.Description;
            copy.Price = product.Price;
            copy.Currency = product.Currency;
            copy.IsHidden = product.IsHidden;
            copy.Images = product.Images != null
                ? await UploadingNecessaryImages(product.Images, uploadToServer, timeoutMs).ConfigureAwait(false)
                : null;
            return (T)copy;
        }

        /// <summary>Baileys <c>uploadingNecessaryImages</c>: uploads (in parallel) the images that are not already on WhatsApp's servers, keeping the order.</summary>
        public static async Task<List<ProductImage>> UploadingNecessaryImages(IEnumerable<ProductImage> images, UploadToServer uploadToServer, ulong timeoutMs = 30_000)
        {
            var results = await Task.WhenAll(images.Select(async img =>
            {
                if (img.Url != null && img.Url.Contains(".whatsapp.net"))
                {
                    return ProductImage.FromUrl(img.Url);
                }

                var data = await GetImageBytes(img).ConfigureAwait(false);
                var sha = Convert.ToBase64String(SHA256.HashData(data));

                var uploaded = await uploadToServer(new MemoryStream(data), new MediaUploadOptions
                {
                    MediaType = "product-catalog-image",
                    FileEncSha256B64 = sha,
                    TimeOutMs = timeoutMs,
                }).ConfigureAwait(false);

                if (uploaded?.DirectPath == null)
                {
                    throw new Boom("Failed to upload product image", new BoomData(500));
                }

                return ProductImage.FromUrl(MediaMessageUtil.GetUrlFromDirectPath(uploaded.DirectPath));
            })).ConfigureAwait(false);

            return results.ToList();
        }

        private static async Task<byte[]> GetImageBytes(ProductImage img)
        {
            if (img.Data != null) return img.Data;
            if (img.Stream != null)
            {
                using var ms = new MemoryStream();
                await img.Stream.CopyToAsync(ms).ConfigureAwait(false);
                return ms.ToArray();
            }
            if (img.Url != null)
            {
                return await MediaMessageUtil.HttpClient.GetByteArrayAsync(img.Url).ConfigureAwait(false);
            }
            throw new Boom("Product image has no data", new BoomData(400));
        }

        private static Dictionary<string, string?> ParseImageUrls(BinaryNode? mediaNode)
        {
            var imgNode = GetBinaryNodeChild(mediaNode, "image");
            return new Dictionary<string, string?>
            {
                ["requested"] = ChildString(imgNode, "request_image_url"),
                ["original"] = ChildString(imgNode, "original_image_url"),
            };
        }

        private static CatalogStatus ParseStatusInfo(BinaryNode collectionNode)
        {
            var node = GetBinaryNodeChild(collectionNode, "status_info");
            return new CatalogStatus
            {
                Status = ChildString(node, "status"),
                CanAppeal = ChildString(node, "can_appeal") == "true",
            };
        }

        /// <summary>Baileys chats.ts <c>getBusinessProfile</c> result parsing: null when the response has no <c>profile</c> node.</summary>
        public static WABusinessProfile? ParseBusinessProfile(BinaryNode results)
        {
            var profileNode = GetBinaryNodeChild(results, "business_profile");
            var profiles = GetBinaryNodeChild(profileNode, "profile");
            if (profiles == null)
            {
                return null;
            }

            var address = GetBinaryNodeChild(profiles, "address");
            var description = GetBinaryNodeChild(profiles, "description");
            var website = GetBinaryNodeChild(profiles, "website");
            var email = GetBinaryNodeChild(profiles, "email");
            var category = GetBinaryNodeChild(GetBinaryNodeChild(profiles, "categories"), "category");
            var businessHours = GetBinaryNodeChild(profiles, "business_hours");
            var businessHoursConfig = businessHours != null ? GetBinaryNodeChildren(businessHours, "business_hours_config") : null;
            var websiteStr = ContentString(website);

            return new WABusinessProfile
            {
                Wid = profiles.getattr("jid"),
                Address = ContentString(address),
                Description = NullIfEmpty(ContentString(description)) ?? "",
                Website = !string.IsNullOrEmpty(websiteStr) ? new List<string> { websiteStr } : new List<string>(),
                Email = ContentString(email),
                Category = ContentString(category),
                BusinessHours = new WABusinessHours
                {
                    Timezone = businessHours?.getattr("timezone"),
                    BusinessConfig = businessHoursConfig?.Select(n => new WABusinessHoursConfig
                    {
                        DayOfWeek = n.getattr("day_of_week"),
                        Mode = n.getattr("mode"),
                        OpenTime = int.TryParse(n.getattr("open_time"), out var open) ? open : null,
                        CloseTime = int.TryParse(n.getattr("close_time"), out var close) ? close : null,
                    }).ToList(),
                },
            };
        }

        private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
    }
}
