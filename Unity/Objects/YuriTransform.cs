using UnityEngine;

namespace YuriSync.Objects
{
    public enum PoseSpace { Local, World }

    /// <summary>姿态通道的采样配置，插值和所有权校验在房间的统一姿态循环里处理。</summary>
    public sealed class YuriTransform : YuriBehaviour
    {
        public Transform target;
        public bool syncPosition = true;
        public bool syncRotation = true;
        public bool syncScale;
        public bool interpolatePosition = true;
        public bool interpolateRotation = true;
        public bool interpolateScale = true;
        public PoseSpace coordinateSpace;
        private void Reset() => target = transform;
        private void Awake() { if (target == null) target = transform; }
    }
}
