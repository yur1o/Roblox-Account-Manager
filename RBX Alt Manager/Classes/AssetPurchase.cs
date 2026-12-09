using Newtonsoft.Json.Linq;
using RestSharp;
using System.Threading.Tasks;

namespace RBX_Alt_Manager.Classes
{
    public sealed class AssetDetails
    {
        public long Id, Cost = -1; // Cost -1: not for sale
        public string Name = "Unknown";
        public JObject Raw;
    }

    // Looking up and buying a catalog asset, shared by the classic MissingAssetControl and the modern missing-assets dialog.
    public static class AssetPurchase
    {
        // Null when Roblox kept refusing (after the same retries the classic control always made).
        public static async Task<AssetDetails> FetchAsync(long AssetId, Account As = null)
        {
            Account Acc = As ?? AccountManager.SelectedAccount ?? AccountManager.LastValidAccount;

            for (int Attempts = 1; Attempts <= 8; Attempts++)
            {
                var Request = new RestRequest($"v2/assets/{AssetId}/details");

                Request.AddCookie(".ROBLOSECURITY", Acc?.SecurityToken ?? "", "/", ".roblox.com");

                var Response = await AccountManager.EconClient.ExecuteAsync(Request);

                Acc?.ApplyRotatedCookie(Response);

                if (Response.IsSuccessful)
                {
                    JObject Asset = JObject.Parse(Response.Content);

                    return new AssetDetails
                    {
                        Id = AssetId,
                        Raw = Asset,
                        Name = Asset["Name"]?.Value<string>() ?? "Unknown",
                        Cost = Asset["IsForSale"].Value<bool>() ? Asset["PriceInRobux"]?.Value<long>() ?? -1 : -1
                    };
                }

                await Task.Delay(350 * Attempts);
            }

            return null;
        }

        public static bool CanBuy(JObject Asset) => Asset.ContainsKey("ProductId") && Asset.ContainsKey("PriceInRobux") && Asset.ContainsKey("Creator");

        // Message is null when nothing should be shown (no CSRF token: same silent no-op as before).
        public static async Task<(bool Ok, string Title, string Message)> BuyAsync(Account Acc, AssetDetails D, string PriceText)
        {
            if (!Acc.GetCSRFToken(out string CSRF)) return (false, null, null);

            var Request = new RestRequest($"v1/purchases/products/{D.Raw["ProductId"].Value<long>()}", Method.Post);

            Request.AddJsonBody(new { expectedCurrency = 1, expectedPrice = D.Raw["PriceInRobux"].Value<long>(), expectedSellerId = D.Raw["Creator"]["Id"].Value<long>() });
            Request.AddHeader("X-CSRF-Token", CSRF);
            Request.AddCookie(".ROBLOSECURITY", Acc.SecurityToken, "/", ".roblox.com");

            var Response = await Acc.ExecuteAsync(AccountManager.EconClient, Request);

            Program.Logger.Info($"Attempting to purchase {D.Id} (Product: {D.Raw["ProductId"]}): [{Response.StatusCode}] {Response.Content}");

            if (Response.IsSuccessful && Response.Content.TryParseJson(out JObject Rsp))
                return Rsp["purchased"].Value<bool>()
                    ? (true, "Purchase Asset", $"Successfully purchased {D.Name} for {PriceText}")
                    : (false, Rsp["title"].Value<string>(), $"Failed to purchase {D.Name}: {Rsp["errorMsg"].Value<string>()}");

            return (false, "Purchase Asset", $"Failed to purchase {D.Name} [{Response.StatusCode}]\n\n{Response.Content}");
        }
    }
}
