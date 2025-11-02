using ClientCore;
using ClientCore.Extensions;
using Microsoft.Xna.Framework;
using Rampastring.XNAUI;
using Rampastring.XNAUI.XNAControls;
using ClientGUI;


namespace DTAClient.DXGUI.Generic.OptionPanels
{
    class ExtensionOptionsPanel : XNAOptionsPanel
    {
        public ExtensionOptionsPanel(WindowManager windowManager, UserINISettings iniSettings)
            : base(windowManager, iniSettings)
        {
        }

        public override void Initialize()
        {
            base.Initialize();

            Name = "ExtensionOptionsPanel";

            var lblDescription = new XNALabel(WindowManager);
            lblDescription.Name = "lblDescription";
            lblDescription.ClientRectangle = new Rectangle(12, 12, 0, 0);
            lblDescription.Text = "Extension Options".L10N("Client:DTAConfig:ExtensionOptions");

            // 这里可以添加更多的控件
            // 暂时留空，等后续填充内容

            AddChild(lblDescription);
        }

        public override void Load()
        {
            base.Load();
            // 加载设置
        }

        public override bool Save()
        {
            bool restartRequired = base.Save();
            // 保存设置
            return restartRequired;
        }

        public override bool RefreshPanel()
        {
            bool valuesChanged = base.RefreshPanel();
            // 刷新面板
            return valuesChanged;
        }
    }
}