using System;
using System.Collections.Generic;
using System.Globalization;
using YuriSync.Core;

namespace YuriSync.Objects
{
    /// <summary>
    /// 普通房的房主常驻到离房。网络槽只用于路由，和玩家的准备位置、对局座次分离。
    /// 链路准入通过后才分配槽位。离房后重用槽位时旧连接、旧序号都不能操作新成员。
    /// </summary>
    public sealed class YuriRoomHost : IDisposable
    {
        public enum Input : byte { Loaded, Data, Start, Return }

        public readonly struct Command
        {
            public readonly Input Kind;
            public readonly ArraySegment<byte> Body;
            public Command(Input kind, ArraySegment<byte> body = default) { Kind = kind; Body = body; }
        }

        public sealed class View
        {
            public ulong[] Members { get; }
            public bool Playing { get; }
            public uint Loaded { get; }
            internal View(ulong[] members, bool playing, uint loaded)
            {
                Members = (ulong[])members.Clone();
                Playing = playing;
                Loaded = loaded;
            }
        }

        public sealed class Member : IPeer<View>
        {
            public readonly ulong Id;
            public readonly int Slot;
            public readonly long Epoch;
            public Frame<View> Latest { get; private set; }
            public bool Closed { get; private set; }
            internal Member(ulong id, int slot, long epoch) { Id = id; Slot = slot; Epoch = epoch; }
            void IPeer<View>.Post(Frame<View> frame) => Latest = frame;
            void IPeer<View>.Close() => Closed = true;
        }

        private sealed class World : IWorld<Command, View>
        {
            internal readonly ulong[] Members;
            internal bool Playing;
            private uint loaded;
            public long Version { get; private set; }
            public bool Finished => false;
            internal World(int capacity) => Members = new ulong[capacity];
            public void Advance(double now) { }
            public void Connected(int seat, double now) => Version++;
            public void Disconnected(int seat, double now)
            {
                Members[seat] = 0;
                loaded &= ~(1u << seat);
                Version++;
            }

            public bool Apply(int seat, Command command, double now)
            {
                switch (command.Kind)
                {
                    case Input.Loaded:
                        if ((loaded & (1u << seat)) != 0) return false;
                        loaded |= 1u << seat;
                        break;
                    case Input.Data:
                        return (loaded & (1u << seat)) != 0 && command.Body.Count > 0;
                    case Input.Start:
                    case Input.Return:
                        if (seat != 0 || Playing == (command.Kind == Input.Start)) return false;
                        Playing = command.Kind == Input.Start;
                        break;
                    default: return false;
                }
                Version++;
                return true;
            }

            public View View(int seat) => new View(Members, Playing, loaded);
        }

        private readonly World world;
        private readonly SeatGrant[] grants;
        private readonly Dictionary<ulong, Member> members = new();
        private readonly Room<Command, View> room;
        private long epoch;
        private bool disposed;
        public Member Owner { get; }
        public bool Playing => world.Playing;
        public int Count => members.Count;

        public YuriRoomHost(ulong lobby, ulong owner, int capacity)
        {
            if (owner == 0 || lobby == 0 || capacity < 1 || capacity > 24)
                throw new ArgumentOutOfRangeException(nameof(capacity));
            world = new World(capacity);
            grants = new SeatGrant[capacity];
            for (int i = 0; i < grants.Length; i++)
                grants[i] = new SeatGrant(i.ToString(CultureInfo.InvariantCulture), Guid.NewGuid().ToString("N"));
            room = new Room<Command, View>(new RoomKey("steam-" + lobby), grants, world);
            Owner = Attach(owner);
        }

        public Member Attach(ulong id)
        {
            if (disposed || id == 0 || Playing || members.ContainsKey(id)) return null;
            int slot = Array.IndexOf(world.Members, 0UL);
            if (slot < 0) return null;
            var peer = new Member(id, slot, ++epoch);
            world.Members[slot] = id;
            if (room.Join(grants[slot].Player, grants[slot].Ticket, peer) != slot)
            {
                world.Members[slot] = 0;
                return null;
            }
            members.Add(id, peer);
            return peer;
        }

        public bool Submit(Member member, long sequence, Command input)
        {
            if (disposed || member == null || member.Closed || sequence != member.Latest.Next ||
                !room.Submit(member.Slot, member, sequence, input)) return false;
            return member.Latest.Status == Status.Applied && !member.Latest.Duplicate;
        }

        public void Detach(Member member)
        {
            if (disposed || member == null || member == Owner ||
                !members.TryGetValue(member.Id, out var current) || current != member) return;
            members.Remove(member.Id);
            room.Leave(member.Slot, member);
            ((IPeer<View>)member).Close();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            room.Close();
            members.Clear();
        }
    }
}
