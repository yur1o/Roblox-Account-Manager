using Newtonsoft.Json.Linq;
using RBX_Alt_Manager.Forms;
using RestSharp;
using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace RBX_Alt_Manager.Classes
{
    public partial class MissingAssetControl : UserControl
    {
        private long AssetId, Cost;
        private string AssetName;
        private JObject Asset;

        public MissingAssetControl(long AssetId)
        {
            InitializeComponent();

            this.AssetId = AssetId;

            AssetImage.SizeMode = PictureBoxSizeMode.Zoom;
            
            ParentChanged += MissingAssetControl_ParentChanged;
        }

        public MissingAssetControl(string Name, long Price, string Image)
        {
            InitializeComponent();

            AssetNameLabel.Text = Name;
            PriceLabel.Text = $"R${Price}";

            AssetImage.SizeMode = PictureBoxSizeMode.Zoom;
            AssetImage.Load(Image);

            ParentChanged += MissingAssetControl_ParentChanged;
        }

        private async void MissingAssetControl_Load(object sender, EventArgs e)
        {
            await Download();

            AssetNameLabel.Text = AssetName;
            AssetNameLabel.LinkColor = ThemeEditor.LabelForeground;
            AssetNameLabel.VisitedLinkColor = ThemeEditor.LabelForeground;
            AssetNameLabel.Links.Add(0, AssetName.Length, $"https://www.roblox.com/catalog/{AssetId}/-");
            AssetNameLabel.LinkClicked += (s, e) => Process.Start(e.Link.LinkData as string);
            
            PriceLabel.Text = Cost == 0 ? "Price: Free" : (Cost > 0 ? $"Price: {Cost}" : "Price: N/A");

            if (Cost < 0)
            {
                BuyButton.Enabled = false;
                BuyButton.BackColor = ControlPaint.Dark(BuyButton.BackColor, 0.06f);
            }

            AssetImage.Load(await Batch.GetImage(AssetId, "Asset"));
        }

        private async Task Download()
        {
            AssetDetails D = await AssetPurchase.FetchAsync(AssetId);

            if (D == null) return;

            Asset = D.Raw;
            AssetName = D.Name;
            Cost = D.Cost;
        }

        private void MissingAssetControl_ParentChanged(object sender, EventArgs e)
        {
            Width = Parent.Width - 26;
            Parent.SizeChanged += Parent_SizeChanged;
        }

        private async void BuyButton_Click(object sender, EventArgs e)
        {
            if (Asset == null || !AssetPurchase.CanBuy(Asset)) return;

            if (Parent?.Parent is MissingAssets MA && Utilities.YesNoPrompt($"Purchase {AssetName}", $"Are you sure you want to purchase {AssetName} for {PriceLabel.Text}?", "This action is irreversable.", false))
            {
                BuyButton.Enabled = false;
                BuyButton.BackColor = ControlPaint.Dark(BuyButton.BackColor, 0.06f);

                var (Ok, Title, Message) = await AssetPurchase.BuyAsync(MA.account, new AssetDetails { Id = AssetId, Name = AssetName, Cost = Cost, Raw = Asset }, PriceLabel.Text);

                if (Message != null) Dialogs.Show(Message, Title, MessageBoxButtons.OK, Ok ? MessageBoxIcon.Information : MessageBoxIcon.Error);
            }
        }

        private void Parent_SizeChanged(object sender, EventArgs e) => Width = Parent.Width - 26;
    }
}