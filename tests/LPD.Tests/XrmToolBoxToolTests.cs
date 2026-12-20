using System;
using System.ComponentModel.Composition;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using LPD.XTB;
using XrmToolBox.Extensibility.Interfaces;
using Xunit;

namespace LPD.Tests
{
    /// <summary>Smoke test: the tool is exposed to XrmToolBox (MEF) and its screen builds without a connection.</summary>
    public class XrmToolBoxToolTests
    {
        [Fact]
        public void Plugin_is_exported_with_metadata()
        {
            var export = typeof(LivePluginDebuggerPlugin).GetCustomAttributes(typeof(ExportAttribute), false).Cast<ExportAttribute>().Single();
            Assert.Equal(typeof(IXrmToolBoxPlugin), export.ContractType);

            var metadata = typeof(LivePluginDebuggerPlugin).GetCustomAttributes(typeof(ExportMetadataAttribute), false)
                .Cast<ExportMetadataAttribute>().ToDictionary(m => m.Name, m => m.Value as string);
            foreach (var key in new[] { "Name", "Description", "SmallImageBase64", "BigImageBase64", "BackgroundColor", "PrimaryFontColor", "SecondaryFontColor" })
            {
                Assert.False(string.IsNullOrEmpty(metadata[key]), key);
            }
            Assert.NotEmpty(Convert.FromBase64String(metadata["SmallImageBase64"]));
        }

        [Fact]
        public void Control_builds_without_connection()
        {
            Exception failure = null;
            var thread = new Thread(() =>
            {
                try
                {
                    using (var form = new Form())
                    {
                        var control = (Control)new LivePluginDebuggerPlugin().GetControl();
                        form.Controls.Add(control);
                        form.Show();
                        Application.DoEvents();
                        Assert.True(control.Controls.Count > 0);
                        form.Close();
                    }
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();

            Assert.Null(failure);
        }
    }
}
