using System;
using YuriSync.Client;
using YuriSync.Unity;

namespace YuriSync.Objects
{
    /// <summary>应用只解析已认证对象的身份。返回零表示该连接尚未拥有有效玩家。</summary>
    public interface IMatchIdentity<TCaller>
    {
        ulong Identify(YuriIdentity player);
        TCaller Caller(ulong player, RoomPeer peer, bool isReceipt);
    }

    /// <summary>
    /// 一局只绑定一个同步入口。Submit 返回已受理发送，Received 的第二个参数才是裁决，
    /// 空值表示首次入场或其他玩家、时钟触发的推送。收到回执时 Pending 已解除。
    /// </summary>
    public abstract class MatchSync<TAction, TView> : IDisposable where TAction : notnull where TView : class
    {
        public abstract bool Online { get; }
        public abstract bool Pending { get; }
        public abstract double Time { get; }
        public abstract bool Submit(TAction action);
        public abstract void Update();
        /// <summary>重新读取当前可见内容。比赛连接持续接收完整状态，普通房按需补取。</summary>
        public virtual void Refresh() => Update();
        public event Action<TView, bool?> Received;
        protected void Deliver(TView view, bool? accepted)
        {
            if (view != null) Received?.Invoke(view, accepted);
        }

        public virtual void Dispose() => Received = null;

        public static MatchSync<TAction, TView> InRoom<TCaller>(YuriBehaviour owner, uint match,
            IMatchIdentity<TCaller> identity, Func<TCaller, TAction, bool> apply, Func<TCaller, TView> view) =>
            new ObjectMatchSync<TAction, TView, TCaller>(owner, match, identity, apply, view);

        // 已有比赛连接负责序号、重连和时钟。适配器仅借用连接，退出时由原持有者释放。
        public static MatchSync<TAction, TView> Bind<TWire>(GameSession<TAction, TWire> session,
            Func<Snapshot<TWire>, TView> view, Action<Snapshot<TWire>> observed = null, Action<Exception> failed = null) =>
            Bind(session, action => action, view, observed, failed);

        // 场景对象的代次、网络编号等只在房主校验时使用，无需改变独立比赛服协议。
        public static MatchSync<TAction, TView> Bind<TInput, TWire>(GameSession<TInput, TWire> session,
            Func<TAction, TInput> encode, Func<Snapshot<TWire>, TView> view,
            Action<Snapshot<TWire>> observed = null, Action<Exception> failed = null) where TInput : notnull =>
            new Session<TInput, TWire>(session, encode, view, observed, failed);

        private sealed class Session<TInput, TWire> : MatchSync<TAction, TView> where TInput : notnull
        {
            private readonly GameSession<TInput, TWire> source;
            private readonly Func<TAction, TInput> encode;
            private readonly Func<Snapshot<TWire>, TView> project;
            private readonly Action<Snapshot<TWire>> observed;
            private readonly Action<Exception> failed;
            private bool closed;

            internal Session(GameSession<TInput, TWire> session, Func<TAction, TInput> encode, Func<Snapshot<TWire>, TView> view,
                Action<Snapshot<TWire>> observed, Action<Exception> failed)
            {
                source = session ?? throw new ArgumentNullException(nameof(session));
                this.encode = encode ?? throw new ArgumentNullException(nameof(encode));
                project = view ?? throw new ArgumentNullException(nameof(view));
                this.observed = observed;
                this.failed = failed;
                source.Received += Receive;
            }

            public override bool Online => !closed && source.Online;
            public override bool Pending => !closed && source.Pending;
            public override double Time => source.Time;
            public override bool Submit(TAction action)
            {
                if (!Online || Pending || action is null) return false;
                try { return source.Submit(encode(action)); }
                catch (Exception error) when (failed != null) { failed(error); return false; }
            }

            private void Receive(Snapshot<TWire> frame)
            {
                if (closed) return;
                Deliver(project(frame), frame.Sequence == 0 ? null : frame.Status == Receipt.Applied);
                observed?.Invoke(frame);
            }

            public override void Update()
            {
                if (!closed) source.Update();
            }

            public override void Dispose()
            {
                closed = true;
                source.Received -= Receive;
                base.Dispose();
            }
        }
    }

}
