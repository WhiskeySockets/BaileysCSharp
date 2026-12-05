namespace BaileysCSharp.Core.Types.Business
{
    /// <summary>
    /// Baileys <c>WAMediaUpload</c> restricted to what product images accept: either an already uploaded image (<see cref="Url"/>) or raw
    /// bytes / a stream that <c>BusinessUtils.UploadingNecessaryImages</c> uploads first.
    /// </summary>
    public class ProductImage
    {
        /// <summary>The (already uploaded) image url; urls on <c>.whatsapp.net</c> are not uploaded again.</summary>
        public string? Url { get; init; }

        /// <summary>Raw image bytes to upload.</summary>
        public byte[]? Data { get; init; }

        /// <summary>A stream with the image to upload (read to the end).</summary>
        public Stream? Stream { get; init; }

        public static ProductImage FromUrl(string url) => new() { Url = url };

        public static ProductImage FromBytes(byte[] data) => new() { Data = data };

        public static ProductImage FromStream(Stream stream) => new() { Stream = stream };

        public static implicit operator ProductImage(byte[] data) => FromBytes(data);
    }

    /// <summary>Baileys <c>ProductBase</c>.</summary>
    public class ProductBase
    {
        public string? Name { get; set; }
        public string? RetailerId { get; set; }
        public string? Url { get; set; }
        public string? Description { get; set; }
        public decimal? Price { get; set; }
        public string? Currency { get; set; }
        public bool? IsHidden { get; set; }
    }

    /// <summary>Baileys <c>ProductUpdate</c> (<c>ProductCreate</c> without the origin country): the fields to change, undefined (null) fields are not sent.</summary>
    public class ProductUpdate : ProductBase
    {
        /// <summary>Images of the product (an empty/null list sends no <c>media</c> node).</summary>
        public List<ProductImage>? Images { get; set; }
    }

    /// <summary>Baileys <c>ProductCreate</c>.</summary>
    public class ProductCreate : ProductUpdate
    {
        /// <summary>ISO country code for the product origin. Null (Baileys: undefined) marks the product as <c>COUNTRY_ORIGIN_EXEMPT</c>.</summary>
        public string? OriginCountryCode { get; set; }
    }

    /// <summary>Baileys <c>Product</c> as parsed from a <c>product</c> node (<c>parseProductNode</c>).</summary>
    public class Product : ProductBase
    {
        public string Id { get; set; } = "";

        /// <summary>Baileys <c>imageUrls</c> (<c>requested</c> and <c>original</c>).</summary>
        public Dictionary<string, string?> ImageUrls { get; set; } = new();

        /// <summary>Baileys <c>reviewStatus</c> (<c>whatsapp</c>).</summary>
        public Dictionary<string, string?> ReviewStatus { get; set; } = new();

        /// <summary>Baileys <c>availability</c> (always <c>in stock</c>).</summary>
        public string Availability { get; set; } = "in stock";
    }

    /// <summary>Baileys <c>GetCatalogOptions</c>.</summary>
    public class GetCatalogOptions
    {
        /// <summary>Cursor to start from.</summary>
        public string? Cursor { get; set; }

        /// <summary>Number of products to fetch (default 10).</summary>
        public int? Limit { get; set; }

        public string? Jid { get; set; }
    }

    /// <summary>The result of Baileys <c>parseCatalogNode</c>.</summary>
    public class CatalogResult
    {
        public List<Product> Products { get; set; } = new();
        public string? NextPageCursor { get; set; }
    }

    /// <summary>Baileys <c>CatalogStatus</c>.</summary>
    public class CatalogStatus
    {
        public string? Status { get; set; }
        public bool CanAppeal { get; set; }
    }

    /// <summary>Baileys <c>CatalogCollection</c>.</summary>
    public class CatalogCollection
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public List<Product> Products { get; set; } = new();
        public CatalogStatus Status { get; set; } = new();
    }

    /// <summary>The result of Baileys <c>parseCollectionsNode</c>.</summary>
    public class CollectionsResult
    {
        public List<CatalogCollection> Collections { get; set; } = new();
    }

    /// <summary>Baileys <c>OrderPrice</c>.</summary>
    public class OrderPrice
    {
        public string? Currency { get; set; }
        public decimal Total { get; set; }
    }

    /// <summary>Baileys <c>OrderProduct</c>.</summary>
    public class OrderProduct
    {
        public string? Id { get; set; }
        public string? ImageUrl { get; set; }
        public string? Name { get; set; }
        public decimal Quantity { get; set; }
        public string? Currency { get; set; }
        public decimal Price { get; set; }
    }

    /// <summary>Baileys <c>OrderDetails</c>.</summary>
    public class OrderDetails
    {
        public OrderPrice Price { get; set; } = new();
        public List<OrderProduct> Products { get; set; } = new();
    }

    /// <summary>The result of Baileys <c>productDelete</c>.</summary>
    public class ProductDeleteResult
    {
        public int Deleted { get; set; }
    }
}
