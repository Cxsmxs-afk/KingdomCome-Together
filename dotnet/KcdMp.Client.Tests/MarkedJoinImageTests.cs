// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
using System.Text;
using System.Xml.Linq;
using KcdMp.Client;
using Xunit;

namespace KcdMp.Client.Tests;

public class MarkedJoinImageTests
{
    [Fact]
    public void A_definitive_refusal_retires_only_its_own_admitted_order()
    {
        var ledger = new GameBridge.OpenHostSaveOrders();
        var identify = new GameBridge.HostSaveOrder(Guid.NewGuid(), Guid.NewGuid(), 7, 8, 9, 10, 11,
            "identify-ticket", "deferred", Guid.Empty);
        var transfer = identify with { Attempt = Guid.NewGuid(), Ticket = "transfer-ticket", Phase = "saving", Marker = Guid.NewGuid() };
        Assert.True(ledger.Admit(identify));
        Assert.True(ledger.Admit(transfer));
        Assert.False(ledger.Admit(transfer with { Attempt = Guid.NewGuid() }));
        Assert.False(ledger.Refused(identify with { Agent = Guid.NewGuid() }));
        Assert.False(ledger.Refused(identify with { Generation = 12 }));
        Assert.False(ledger.Refused(identify with { LogIncarnation = 12 }));
        Assert.True(ledger.Refused(identify));
        Assert.False(ledger.Refused(identify));
        Assert.True(ledger.Any);
        Assert.True(ledger.Refused(transfer));
        Assert.False(ledger.Any);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_terminal_for_transfer_only_retires_that_order_across_cancel(bool beforeCancel)
    {
        var orders = new GameBridge.OpenHostSaveOrders();
        var identify = new GameBridge.HostSaveOrder(Guid.NewGuid(), Guid.NewGuid(), 7, 8, 9, 10, 11,
            "identify", "deferred", Guid.Empty);
        var transfer = identify with { Attempt = Guid.NewGuid(), Phase = "saving", Ticket = "transfer", Marker = Guid.NewGuid() };
        Assert.True(orders.Admit(identify));
        Assert.True(orders.Admit(transfer));
        Assert.False(orders.Confirmed(transfer with { LogIncarnation = 12 }));
        Assert.False(orders.Confirmed(transfer with { World = 99 }));
        Assert.False(orders.Confirmed(transfer with { Agent = Guid.NewGuid() }));
        if (beforeCancel) Assert.True(orders.Confirmed(transfer));
        // FinishHostJoin transfers this very ledger to the guard if any order is outstanding.
        var abandoned = orders;
        if (!beforeCancel) Assert.True(abandoned.Confirmed(transfer));
        Assert.False(abandoned.Confirmed(transfer));
        Assert.True(abandoned.Any);
        Assert.True(abandoned.Refused(identify));
        Assert.False(abandoned.Any);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Only_the_matching_manual_image_can_supply_the_offer_in_either_order(bool foreignFirst)
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, "playline4")).FullName;
            var nonce = Guid.NewGuid();
            var raw = WhsSave.Inflate(WhsSaveTests.File(WhsSaveTests.Pair().Item1));
            byte[] Image(string marker, int id, string type = "ManualSave")
            {
                var xml = new XElement("C_SaveGameDescription", new XAttribute("QuestNameOverride", marker),
                    new XAttribute("SaveId", id), new XAttribute("SaveType", type));
                return WhsSave.Deflate(JoinCalendarTestEngine.CryDescription(xml), raw.Raw, raw.FooterTail);
            }
            byte[]? Observe(byte[] image, int slot)
            {
                string path = Path.Combine(folder, $"save{slot:D3}.whs");
                File.WriteAllBytes(path, image);
                return GameBridge.ReadMarkedJoinImage(root, path, nonce, Convert.FromHexString(WhsSave.Verify(image).Md5));
            }
            string tag = "kct_jms_" + nonce.ToString("N");
            var own = Image(tag, 43);
            if (foreignFirst) Assert.Null(Observe(Image("", 42), 42));
            var offered = Observe(own, 43);
            Assert.Equal(own, offered);
            if (!foreignFirst) Assert.Null(Observe(Image("", 44), 44));
            Assert.Null(Observe(Image(tag, 44), 43));
            Assert.Null(Observe(Image(tag, 43, "AutoSave"), 43));
            Assert.Null(Observe(Image("kct_jms_" + Guid.NewGuid().ToString("N"), 43), 43));
            var child = new XElement("C_SaveGameDescription", new XElement("Spoof",
                new XAttribute("QuestNameOverride", tag), new XAttribute("SaveId", 43), new XAttribute("SaveType", "ManualSave")));
            Assert.Null(Observe(WhsSave.Deflate(JoinCalendarTestEngine.CryDescription(child), raw.Raw, raw.FooterTail), 43));
            var duplicate = Encoding.UTF8.GetBytes($"<C_SaveGameDescription SaveId='43' SaveId='43' SaveType='ManualSave' QuestNameOverride='{tag}'/>");
            Assert.Null(Observe(WhsSave.Deflate(duplicate, raw.Raw, raw.FooterTail), 43));
            var corrupt = (byte[])own.Clone();
            corrupt[^60] ^= 1;
            string path = Path.Combine(folder, "save043.whs");
            File.WriteAllBytes(path, corrupt);
            Assert.Null(GameBridge.ReadMarkedJoinImage(root, path, nonce, null));
            Assert.Equal(own, offered);
        }
        finally { Directory.Delete(root, true); }
    }
}
