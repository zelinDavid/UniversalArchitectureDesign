using System;
using System.Collections.Concurrent;
using UnityEngine;
using UnityEngine.Scripting;

namespace Game.AOT.Network
{
    /// <summary>
    /// 后台线程到 Unity 主线程的事件泵。
    /// TCP/UDP 的连接、收包、异常回调都产生于工作线程，统一 Post 到这里在主线程执行，
    /// 热更层收到的事件因此可以安全访问 UnityEngine API。
    /// </summary>
    public static class NetworkDispatcher
    {
        /// <summary>单帧最多处理的事件数，避免突发流量卡住主线程。</summary>
        private const int MaxActionsPerFrame = 500;

        private static readonly ConcurrentQueue<Action> Actions = new ConcurrentQueue<Action>();
        private static int mainThreadId;

        private static DispatcherBehaviour Behaviour { get; set; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Initialize()
        {
            mainThreadId = System.Threading.Thread.CurrentThread.ManagedThreadId;
            if (Behaviour != null) return;

            var go = new GameObject("[NetworkDispatcher]");
            go.hideFlags = HideFlags.HideInHierarchy;
            UnityEngine.Object.DontDestroyOnLoad(go);
            Behaviour = go.AddComponent<DispatcherBehaviour>();
        }

        /// <summary>把回调派发到主线程；已经在主线程时直接执行。</summary>
        public static void Post(Action action)
        {
            if (action == null) return;

            if (System.Threading.Thread.CurrentThread.ManagedThreadId == mainThreadId)
            {
                action();
                return;
            }

            Actions.Enqueue(action);
        }

        [Preserve]
        private sealed class DispatcherBehaviour : MonoBehaviour
        {
            private void Update()
            {
                int count = 0;
                while (count++ < MaxActionsPerFrame && Actions.TryDequeue(out var action))
                {
                    try
                    {
                        action();
                    }
                    catch (Exception e)
                    {
                        Debug.LogException(e);
                    }
                }
            }
        }
    }
}
