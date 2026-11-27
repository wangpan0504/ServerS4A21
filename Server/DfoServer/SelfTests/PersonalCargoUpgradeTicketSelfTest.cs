using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DfoServer.Game.Inventory;
using DfoServer.Game.Session;
using DfoServer.Infrastructure;
using DfoServer.Network;
using Microsoft.Data.Sqlite;
using Peer = DfoServer.SelfTests.A21OneToOneChatSelfTest.Peer;

namespace DfoServer.SelfTests
{
    /// <summary>
    /// 个人金库扩展券 UPGRADE_CARGO(0x0198) 修复自测。
    ///
    /// 实机证据（2026-11-27）：490003351 的 PVF [action type]=[upgrade cargo]，客户端右键
    /// 发送 UPGRADE_CARGO(0x0198)，body 固定 2 字节 Int16LE Main 槽位（实包 6B-00=107）。
    /// 修复前 handler 忽略 body 直接免费扩容、不验券不扣券；修复后必须严格解析 2B Main
    /// 槽位，并在 OnlineInventoryMutationCommitCoordinator 的 apply 形态（owned lease 锁 +
    /// 同一库存事务）内经 TryUsePersonalCargoUpgradeTicket 验券、扣券、扩容。
    ///
    /// 全部用例走真实 GameProtocolHandler 分发与独立临时 SQLite 库；
    /// 需要 PVF_ARCHIVE_PATH（490003351 真源识别），必须串行执行。锁定与提交失败分别
    /// 使用真实锁语义和 SQLite 触发器失败注入，不伪造结论。
    /// </summary>
    public static class PersonalCargoUpgradeTicketSelfTest
    {
        private const int TicketItemId = 490003351;
        private const int PlainItemId = 3037; // 无色小晶块：普通材料，不是扩展券
        private const short TicketSlot = 107;
        private const byte LockedEquipmentLockId = 9;
        private const ushort CapacityBeforeUpgrade = 184;
        private const ushort CapacityAfterUpgrade = 200;
        private const int AccountId = 63001;
        private const int CharacterId = 63002;

        public static int Run()
        {
            Console.WriteLine("=== PERSONAL_CARGO_UPGRADE_TICKET selftest ===");
            var failures = 0;
            void Check(string name, bool ok)
            {
                Console.WriteLine($"[{(ok ? "PASS" : "FAIL")}] {name}");
                if (!ok)
                    failures++;
            }

            VerifyPvfTicketDefinition(Check);
            try
            {
                var pvfReady = !string.IsNullOrWhiteSpace(
                    Environment.GetEnvironmentVariable("PVF_ARCHIVE_PATH"));
                using var fixture = Fixture.CreateAsync().GetAwaiter().GetResult();
                RunHandlerScenariosAsync(fixture, pvfReady, Check).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Check($"handler scenarios threw: {ex}", false);
            }

            Console.WriteLine(failures == 0
                ? "PERSONAL_CARGO_UPGRADE_TICKET selftest passed"
                : $"PERSONAL_CARGO_UPGRADE_TICKET selftest failed: {failures}");
            return failures == 0 ? 0 : 1;
        }

        // 用例 1：PVF 真源识别。490003351 必须按 [upgrade cargo] 命中下一档语义，
        // 且解析不出显式目标容量（当前 PVF 说明只写"升级至下一个阶段"）。
        private static void VerifyPvfTicketDefinition(Action<string, bool> check)
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PVF_ARCHIVE_PATH")))
            {
                Console.WriteLine("[SKIP] real PVF upgrade-cargo checks: PVF_ARCHIVE_PATH is not set");
                return;
            }

            var entry = ItemMetadataResolver.GetStackableEntry(TicketItemId);
            check(
                "raw PVF contains stackable/chn_490003351.stk",
                entry != null
                && entry.FilePath != null
                && entry.FilePath.Replace('\\', '/').EndsWith(
                    "chn_490003351.stk",
                    StringComparison.OrdinalIgnoreCase));

            var stackable = StackableItemProvider.Load(TicketItemId);
            check(
                "PVF 490003351 is identified as an [upgrade cargo] ticket",
                stackable != null
                && string.Equals(
                    StackableItemProvider.NormalizeType(stackable.ActionTypeName),
                    "[upgrade cargo]",
                    StringComparison.OrdinalIgnoreCase));
            check(
                "PVF 490003351 resolves no explicit target capacity (next-tier semantics)",
                !InventoryCargoUpgradeRule.TryResolvePersonalCargoUpgradeTarget(TicketItemId, out _));
        }

        private static async Task RunHandlerScenariosAsync(
            Fixture fixture,
            bool pvfReady,
            Action<string, bool> check)
        {
            await VerifyMalformedBodyAsync(fixture, check);
            await VerifyEmptySlotAsync(fixture, check);
            await VerifyForeignLeaseAsync(fixture, check);
            if (!pvfReady)
            {
                Console.WriteLine(
                    "[SKIP] PVF-dependent upgrade-cargo scenarios: PVF_ARCHIVE_PATH is not set");
                return;
            }

            await VerifySuccessAndRepeatAsync(fixture, check);
            await VerifyMaxedCapacityAsync(fixture, check);
            await VerifyNonTicketItemAsync(fixture, check);
            await VerifyLockedTicketAsync(fixture, check);
            await VerifyMainListOnlyAsync(fixture, check);
            await VerifyCommitFailureAsync(fixture, check);
            await VerifyConcurrentSingleTicketAsync(fixture, check);
        }

        // 用例 8：畸形 body（null / 0 / 1 / 3+ 字节）都不得升级或扣券，只回失败 ACK。
        private static async Task VerifyMalformedBodyAsync(
            Fixture fixture,
            Action<string, bool> check)
        {
            using var scenario = fixture.CreateScenario(
                CapacityBeforeUpgrade, Main: (TicketSlot, TicketItemId, 1, 0));
            foreach (var body in new[]
                     {
                         null,
                         Array.Empty<byte>(),
                         new byte[] { 0x6B },
                         new byte[] { 0x6B, 0x00, 0x00 },
                     })
            {
                await DispatchAsync(fixture, body);
                var packets = fixture.Peer.Drain();
                check(
                    $"malformed body({body?.Length.ToString() ?? "null"}B) is rejected with {{00 13}} and no refresh",
                    packets.Count == 1 && IsUpgradeCargoFailureAck(packets[0]));
            }

            check(
                "malformed bodies neither consume the ticket nor upgrade capacity",
                LiveLease().Inventory.GetItem(InventoryListType.Main, TicketSlot)?.ItemId == TicketItemId
                && LiveLease().Inventory.GetListParam16(InventoryListType.PersonalCargo)
                    == CapacityBeforeUpgrade
                && LoadFromDb(fixture).GetListParam16(InventoryListType.PersonalCargo)
                    == CapacityBeforeUpgrade
                && LoadFromDb(fixture).GetItem(InventoryListType.Main, TicketSlot) != null);
        }

        // 用例 4：空槽/错误槽失败，容量不变。
        private static async Task VerifyEmptySlotAsync(
            Fixture fixture,
            Action<string, bool> check)
        {
            using var scenario = fixture.CreateScenario(CapacityBeforeUpgrade);
            await DispatchAsync(fixture, SlotBody(TicketSlot));
            var packets = fixture.Peer.Drain();
            check(
                "empty Main slot request fails without capacity change or refresh",
                packets.Count == 1
                && IsUpgradeCargoFailureAck(packets[0])
                && LiveLease().Inventory.GetListParam16(InventoryListType.PersonalCargo)
                    == CapacityBeforeUpgrade
                && LoadFromDb(fixture).GetListParam16(InventoryListType.PersonalCargo)
                    == CapacityBeforeUpgrade);
        }

        // 用例 9：非当前 session 的 lease 不得提交。
        private static async Task VerifyForeignLeaseAsync(
            Fixture fixture,
            Action<string, bool> check)
        {
            using var scenario = fixture.CreateScenario(
                CapacityBeforeUpgrade, Main: (TicketSlot, TicketItemId, 1, 0));
            scenario.RegisterForeignOwner();
            await DispatchAsync(fixture, SlotBody(TicketSlot));
            var packets = fixture.Peer.Drain();
            check(
                "displaced session is rejected without consuming or upgrading",
                packets.Count == 1
                && IsUpgradeCargoFailureAck(packets[0])
                && LoadFromDb(fixture).GetItem(InventoryListType.Main, TicketSlot) != null
                && LoadFromDb(fixture).GetListParam16(InventoryListType.PersonalCargo)
                    == CapacityBeforeUpgrade);

            var applyInvoked = false;
            var displacedCommit = OnlineInventoryMutationCommitCoordinator.TryCommit(
                scenario.Lease,
                "selftest-displaced-cargo-ticket",
                (connection, transaction) =>
                {
                    applyInvoked = true;
                    return true;
                });
            check(
                "displaced lease is rejected by the commit coordinator before apply",
                !displacedCommit && !applyInvoked);
        }

        // 用例 2 + 3：专用 2B 槽位包成功升级一档并扣券；重复请求失败且不再扩容。
        private static async Task VerifySuccessAndRepeatAsync(
            Fixture fixture,
            Action<string, bool> check)
        {
            using var scenario = fixture.CreateScenario(
                CapacityBeforeUpgrade, Main: (TicketSlot, TicketItemId, 1, 0));
            await DispatchAsync(fixture, SlotBody(TicketSlot));
            var packets = fixture.Peer.Drain();
            var ackIndex = packets.FindIndex(IsUpgradeCargoSuccessAck);
            var updateIndex = packets.FindIndex(IsConsumedSlotUpdate);
            var refreshIndex = packets.FindIndex(packet =>
                IsPersonalCargoRefresh(packet, CapacityAfterUpgrade));
            check(
                "captured 2B slot request upgrades once: success ACK, consumed-slot update, cargo refresh",
                ackIndex >= 0 && updateIndex > ackIndex && refreshIndex > updateIndex
                && packets.All(packet =>
                    IsUpgradeCargoSuccessAck(packet)
                    || IsConsumedSlotUpdate(packet)
                    || IsPersonalCargoRefresh(packet, CapacityAfterUpgrade)));

            var live = LiveLease().Inventory;
            check(
                "online state after upgrade: capacity 200 and ticket removed",
                live.GetListParam16(InventoryListType.PersonalCargo) == CapacityAfterUpgrade
                && live.GetItem(InventoryListType.Main, TicketSlot) == null);

            var persisted = LoadFromDb(fixture);
            check(
                "upgraded capacity and consumed slot survive a fresh database load",
                persisted.GetListParam16(InventoryListType.PersonalCargo) == CapacityAfterUpgrade
                && persisted.GetItem(InventoryListType.Main, TicketSlot) == null
                && DbSlotRowCount(fixture, InventoryListType.Main, TicketSlot) == 0);

            // 同一张 stack limit=1 的券不能连续升档：同槽重放必须失败且无刷新。
            await DispatchAsync(fixture, SlotBody(TicketSlot));
            var replayPackets = fixture.Peer.Drain();
            check(
                "replaying the same slot cannot upgrade again or consume anything",
                replayPackets.Count == 1
                && IsUpgradeCargoFailureAck(replayPackets[0])
                && LiveLease().Inventory.GetListParam16(InventoryListType.PersonalCargo)
                    == CapacityAfterUpgrade
                && LoadFromDb(fixture).GetListParam16(InventoryListType.PersonalCargo)
                    == CapacityAfterUpgrade);
        }

        // 用例 6：容量已到顶时失败，券不消失，容量不变。
        private static async Task VerifyMaxedCapacityAsync(
            Fixture fixture,
            Action<string, bool> check)
        {
            using var scenario = fixture.CreateScenario(
                CapacityAfterUpgrade, Main: (TicketSlot, TicketItemId, 1, 0));
            await DispatchAsync(fixture, SlotBody(TicketSlot));
            var packets = fixture.Peer.Drain();
            check(
                "maxed capacity request fails and keeps the ticket",
                packets.Count == 1
                && IsUpgradeCargoFailureAck(packets[0])
                && LiveLease().Inventory.GetItem(InventoryListType.Main, TicketSlot)?.ItemId == TicketItemId
                && LoadFromDb(fixture).GetItem(InventoryListType.Main, TicketSlot) != null
                && LoadFromDb(fixture).GetListParam16(InventoryListType.PersonalCargo)
                    == CapacityAfterUpgrade);
        }

        // 用例 5：非扩展券失败，普通物品和容量均不变（免费扩容漏洞不可复活）。
        private static async Task VerifyNonTicketItemAsync(
            Fixture fixture,
            Action<string, bool> check)
        {
            using var scenario = fixture.CreateScenario(
                CapacityBeforeUpgrade, Main: (TicketSlot, PlainItemId, 5, 0));
            await DispatchAsync(fixture, SlotBody(TicketSlot));
            var packets = fixture.Peer.Drain();
            check(
                "non-ticket item request fails without consuming or upgrading",
                packets.Count == 1
                && IsUpgradeCargoFailureAck(packets[0])
                && LiveLease().Inventory.GetItem(InventoryListType.Main, TicketSlot)?.Count == 5
                && LoadFromDb(fixture).GetItem(InventoryListType.Main, TicketSlot)?.Count == 5
                && LoadFromDb(fixture).GetListParam16(InventoryListType.PersonalCargo)
                    == CapacityBeforeUpgrade);
        }

        // 用例 7：装备锁定的券不消费、不扩容（真实锁语义，不伪造）。
        private static async Task VerifyLockedTicketAsync(
            Fixture fixture,
            Action<string, bool> check)
        {
            using var scenario = fixture.CreateScenario(
                CapacityBeforeUpgrade,
                Main: (TicketSlot, TicketItemId, 1, LockedEquipmentLockId));
            await DispatchAsync(fixture, SlotBody(TicketSlot));
            var packets = fixture.Peer.Drain();
            check(
                "equipment-locked ticket is rejected without consuming or upgrading",
                packets.Count == 1
                && IsUpgradeCargoFailureAck(packets[0])
                && LiveLease().Inventory.GetItem(InventoryListType.Main, TicketSlot)?.ItemId == TicketItemId
                && LoadFromDb(fixture).GetItem(InventoryListType.Main, TicketSlot) != null
                && LoadFromDb(fixture).GetListParam16(InventoryListType.PersonalCargo)
                    == CapacityBeforeUpgrade);
        }

        // 用例 9 补充：专用命令只按 Main 槽处理，放在个人仓库的券不得经 0x0198 消耗。
        private static async Task VerifyMainListOnlyAsync(
            Fixture fixture,
            Action<string, bool> check)
        {
            using var scenario = fixture.CreateScenario(
                CapacityBeforeUpgrade, Cargo: (TicketSlot, TicketItemId, 1));
            await DispatchAsync(fixture, SlotBody(TicketSlot));
            var packets = fixture.Peer.Drain();
            check(
                "ticket stored in PersonalCargo is not reachable through the 2B Main-slot request",
                packets.Count == 1
                && IsUpgradeCargoFailureAck(packets[0])
                && LoadFromDb(fixture).GetItem(InventoryListType.PersonalCargo, TicketSlot) != null
                && LoadFromDb(fixture).GetListParam16(InventoryListType.PersonalCargo)
                    == CapacityBeforeUpgrade);
        }

        // 用例 10：提交失败（SQLite 触发器注入）不回成功 ACK，在线状态从数据库恢复；恢复后重试成功。
        private static async Task VerifyCommitFailureAsync(
            Fixture fixture,
            Action<string, bool> check)
        {
            using var scenario = fixture.CreateScenario(
                CapacityBeforeUpgrade, Main: (TicketSlot, TicketItemId, 1, 0));
            CreateSlotDeleteTrigger(fixture, "cargo_ticket_commit_fail");
            try
            {
                await DispatchAsync(fixture, SlotBody(TicketSlot));
                var packets = fixture.Peer.Drain();
                check(
                    "failed commit returns failure ACK without any success refresh",
                    packets.Count == 1
                    && IsUpgradeCargoFailureAck(packets[0])
                    && !packets.Any(packet => PacketType(packet) == 0x000D || PacketType(packet) == 0x000E));
                check(
                    "failed commit restores online state from database: ticket kept, capacity unchanged",
                    LiveLease().Inventory.GetItem(InventoryListType.Main, TicketSlot)?.ItemId == TicketItemId
                    && LiveLease().Inventory.GetListParam16(InventoryListType.PersonalCargo)
                        == CapacityBeforeUpgrade
                    && LoadFromDb(fixture).GetItem(InventoryListType.Main, TicketSlot) != null
                    && LoadFromDb(fixture).GetListParam16(InventoryListType.PersonalCargo)
                        == CapacityBeforeUpgrade);
            }
            finally
            {
                DropTrigger(fixture, "cargo_ticket_commit_fail");
            }

            await DispatchAsync(fixture, SlotBody(TicketSlot));
            var retryPackets = fixture.Peer.Drain();
            check(
                "retry after commit failure succeeds through the same apply path",
                retryPackets.Any(IsUpgradeCargoSuccessAck)
                && LiveLease().Inventory.GetListParam16(InventoryListType.PersonalCargo)
                    == CapacityAfterUpgrade
                && LoadFromDb(fixture).GetListParam16(InventoryListType.PersonalCargo)
                    == CapacityAfterUpgrade
                && LoadFromDb(fixture).GetItem(InventoryListType.Main, TicketSlot) == null);
        }

        // 并发守护：一张券两个并发请求只允许一次成功，容量恰好升一档。
        private static async Task VerifyConcurrentSingleTicketAsync(
            Fixture fixture,
            Action<string, bool> check)
        {
            using var scenario = fixture.CreateScenario(
                CapacityBeforeUpgrade, Main: (TicketSlot, TicketItemId, 1, 0));
            await Task.WhenAll(
                DispatchAsync(fixture, SlotBody(TicketSlot)),
                DispatchAsync(fixture, SlotBody(TicketSlot)));
            var packets = fixture.Peer.Drain();
            check(
                "two concurrent requests consume one ticket exactly once",
                packets.Count(IsUpgradeCargoSuccessAck) == 1
                && packets.Count(IsUpgradeCargoFailureAck) == 1
                && LiveLease().Inventory.GetListParam16(InventoryListType.PersonalCargo)
                    == CapacityAfterUpgrade
                && LoadFromDb(fixture).GetListParam16(InventoryListType.PersonalCargo)
                    == CapacityAfterUpgrade
                && LoadFromDb(fixture).GetItem(InventoryListType.Main, TicketSlot) == null);
        }

        private static InventoryLease LiveLease()
            => InventoryContext.TryGetLease(CharacterId, out var lease) ? lease : null;

        private static InventoryService LoadFromDb(Fixture fixture)
        {
            using var connection = fixture.Database.OpenConnection();
            return InventoryService.LoadFromDb(connection, CharacterId, AccountId, fixture.Database);
        }

        private static long DbSlotRowCount(
            Fixture fixture,
            InventoryListType listType,
            short slotIndex)
        {
            return fixture.Database.Read(connection =>
            {
                using var command = connection.CreateCommand();
                command.CommandText =
                    "SELECT COUNT(*) FROM character_inventory_items "
                    + "WHERE character_id=@cid AND list_type=@lt AND slot_index=@slot;";
                command.Parameters.AddWithValue("@cid", CharacterId);
                command.Parameters.AddWithValue("@lt", (int)listType);
                command.Parameters.AddWithValue("@slot", (int)slotIndex);
                return Convert.ToInt64(command.ExecuteScalar());
            });
        }

        // 触发器 DDL 不放进业务事务，避免和库存提交互相影响。
        private static void CreateSlotDeleteTrigger(Fixture fixture, string triggerName)
        {
            fixture.Database.Write((connection, transaction) =>
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText =
                    $"CREATE TRIGGER {triggerName} BEFORE DELETE ON character_inventory_items "
                    + "BEGIN SELECT RAISE(ABORT, 'cargo ticket commit failure test'); END;";
                command.ExecuteNonQuery();
            });
        }

        private static void DropTrigger(Fixture fixture, string triggerName)
        {
            fixture.Database.Write((connection, transaction) =>
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = $"DROP TRIGGER IF EXISTS {triggerName};";
                command.ExecuteNonQuery();
            });
        }

        // 实机证据：0x0198 body 是 2 字节 Int16LE 槽位（6B-00=107），没有物品 ID。
        private static byte[] SlotBody(short slotIndex) => BitConverter.GetBytes(slotIndex);

        private static Task DispatchAsync(Fixture fixture, byte[] body)
        {
            return fixture.Protocol.OnPacketReceived_86JP(
                fixture.Peer.Session,
                new GamePacketHeader { cmd = 1, type = (ushort)CmdPacketTypeA21.UPGRADE_CARGO },
                body);
        }

        private static ushort PacketType(byte[] packet) => BitConverter.ToUInt16(packet, 1);

        private static bool IsUpgradeCargoSuccessAck(byte[] packet)
        {
            return packet[0] == 1
                && PacketType(packet) == (ushort)CmdPacketTypeA21.UPGRADE_CARGO
                && packet.Length == 16
                && packet[15] == 1;
        }

        private static bool IsUpgradeCargoFailureAck(byte[] packet)
        {
            return packet[0] == 1
                && PacketType(packet) == (ushort)CmdPacketTypeA21.UPGRADE_CARGO
                && packet.Length == 17
                && packet[15] == 0
                && packet[16] == 0x13;
        }

        // 0x000E 空槽 entry：listType(Main=0) + count(1) + slot i16 + itemId(-1)。
        private static bool IsConsumedSlotUpdate(byte[] packet)
        {
            return packet[0] == 0
                && PacketType(packet) == 0x000E
                && packet[15] == (byte)InventoryListType.Main
                && BitConverter.ToUInt16(packet, 16) == 1
                && BitConverter.ToInt16(packet, 18) == TicketSlot
                && BitConverter.ToInt32(packet, 20) == -1;
        }

        private static bool IsPersonalCargoRefresh(byte[] packet, ushort expectedCapacity)
        {
            return packet[0] == 0
                && PacketType(packet) == 0x000D
                && packet[15] == (byte)InventoryListType.PersonalCargo
                && BitConverter.ToUInt16(packet, 16) == expectedCapacity;
        }

        /// <summary>
        /// 单场景夹具：清理同一测试账号/角色的旧数据、装载并注册在线租约、设置容量与
        /// 种子物品后先落库（业务失败路径会从数据库整体重载在线背包），Dispose 时注销。
        /// </summary>
        private sealed class ScenarioScope : IDisposable
        {
            private readonly Fixture _fixture;
            private readonly List<(Guid SessionId, int CharacterId)> _owners = new();

            internal InventoryLease Lease { get; private set; }

            internal ScenarioScope(
                Fixture fixture,
                ushort capacity,
                (short Slot, int ItemId, int Count, byte EquipmentLockId)? Main = null,
                (short Slot, int ItemId, int Count)? Cargo = null)
            {
                _fixture = fixture;
                try
                {
                    fixture.ResetOwner();
                    InventoryLease lease;
                    using (var connection = fixture.Database.OpenConnection())
                    {
                        var inventory = InventoryService.LoadFromDb(
                            connection, CharacterId, AccountId, fixture.Database);
                        lease = InventoryContext.Register(
                            fixture.Peer.Session.SessionId, CharacterId, inventory);
                        Lease = lease;
                        _owners.Add((lease.SessionId, lease.CharacterId));
                        lock (lease.SyncRoot)
                        {
                            inventory.SetListParam16(InventoryListType.PersonalCargo, capacity);
                            if (Main.HasValue)
                            {
                                if (!inventory.SetItem(InventoryListType.Main, Main.Value.Slot, new ItemCore
                                    {
                                        ItemKind = ItemCore.KindConsumable,
                                        ItemId = Main.Value.ItemId,
                                        Count = Main.Value.Count,
                                        EquipmentLockId = Main.Value.EquipmentLockId,
                                    }))
                                {
                                    throw new InvalidOperationException(
                                        "cargo ticket fixture could not seed the Main slot");
                                }

                                if (Main.Value.EquipmentLockId != 0)
                                {
                                    inventory.EquipmentLocks.Attach(new EquipmentItemLock
                                    {
                                        EquipmentLockId = Main.Value.EquipmentLockId,
                                        State = 1,
                                    });
                                }
                            }

                            if (Cargo.HasValue
                                && !inventory.SetItem(InventoryListType.PersonalCargo, Cargo.Value.Slot,
                                    new ItemCore
                                    {
                                        ItemKind = ItemCore.KindConsumable,
                                        ItemId = Cargo.Value.ItemId,
                                        Count = Cargo.Value.Count,
                                    }))
                            {
                                throw new InvalidOperationException(
                                    "cargo ticket fixture could not seed the PersonalCargo slot");
                            }
                        }
                    }

                    if (!OnlineInventoryMutationCommitCoordinator.TryCommit(
                            lease,
                            "selftest-cargo-ticket-fixture"))
                    {
                        throw new InvalidOperationException(
                            "cargo ticket fixture persistence failed");
                    }
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }

            // 用一个新会话重新注册同一角色的租约，使原会话失去所有权。
            internal void RegisterForeignOwner()
            {
                using var connection = _fixture.Database.OpenConnection();
                var inventory = InventoryService.LoadFromDb(
                    connection, CharacterId, AccountId, _fixture.Database);
                var lease = InventoryContext.Register(Guid.NewGuid(), CharacterId, inventory);
                _owners.Add((lease.SessionId, lease.CharacterId));
            }

            public void Dispose()
            {
                foreach (var (sessionId, characterId) in _owners)
                    InventoryContext.Unregister(sessionId, characterId);
                _owners.Clear();
            }
        }

        private sealed class Fixture : IDisposable
        {
            private readonly string _path;

            private Fixture(
                string path,
                GameDatabase database,
                GameProtocolHandler protocol,
                Peer peer)
            {
                _path = path;
                Database = database;
                Protocol = protocol;
                Peer = peer;
            }

            internal GameDatabase Database { get; }

            internal GameProtocolHandler Protocol { get; }

            internal Peer Peer { get; }

            internal static async Task<Fixture> CreateAsync()
            {
                var path = Path.Combine(
                    Path.GetTempPath(), $"dfo_st_personal_cargo_ticket_{Guid.NewGuid():N}.db");
                var database = new GameDatabase(path, ServerPaths.SchemaFilePath);
                var sessions = new SessionDirectory();
                GameProtocolHandler protocol = null;
                Peer peer = null;
                try
                {
                    protocol = new GameProtocolHandler(sessions, database: database);
                    peer = await Peer.Create(sessions, CharacterId, "cargo-ticket");
                    return new Fixture(path, database, protocol, peer);
                }
                catch
                {
                    peer?.Dispose();
                    protocol?.Dispose();
                    SqliteConnection.ClearAllPools();
                    DeleteDatabaseFiles(path);
                    throw;
                }
            }

            internal ScenarioScope CreateScenario(
                ushort capacity,
                (short Slot, int ItemId, int Count, byte EquipmentLockId)? Main = null,
                (short Slot, int ItemId, int Count)? Cargo = null)
                => new(this, capacity, Main, Cargo);

            // 同一账号/角色在场景之间复用；先清掉库存与账号行，再按新夹具重建。
            internal void ResetOwner()
            {
                Database.Write((connection, transaction) =>
                {
                    using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = @"
DELETE FROM character_inventory_items WHERE character_id=@cid;
DELETE FROM character_container_state WHERE character_id=@cid;
DELETE FROM character_item_locks WHERE character_id=@cid;
DELETE FROM account_cargo_state WHERE account_id=@aid;
DELETE FROM characters WHERE character_id=@cid;
DELETE FROM accounts WHERE account_id=@aid;
INSERT INTO accounts (account_id, m_id, password_hash)
VALUES (@aid, 'cargo-ticket', '');
INSERT INTO characters (character_id, account_id, name, job)
VALUES (@cid, @aid, 'cargo-ticket', 0);";
                    command.Parameters.AddWithValue("@aid", AccountId);
                    command.Parameters.AddWithValue("@cid", CharacterId);
                    command.ExecuteNonQuery();
                });
            }

            public void Dispose()
            {
                Peer.Dispose();
                Protocol.Dispose();
                SqliteConnection.ClearAllPools();
                DeleteDatabaseFiles(_path);
            }

            private static void DeleteDatabaseFiles(string path)
            {
                foreach (var suffix in new[] { "", "-wal", "-shm" })
                {
                    if (File.Exists(path + suffix))
                        File.Delete(path + suffix);
                }
            }
        }
    }
}
