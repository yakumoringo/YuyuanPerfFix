using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace PerfDoctor
{
    // 票 E1-T5：StoreUIManager.CheckRaycast(:179460) 由 Update(:179440) 每帧调用一次。
    // 每次调用固定 new PointerEventData(:179463)，再加最多 5 个 new List<RaycastResult>()：
    //   DockCanvasVerdict(:179506)、RaisedFloatingWindowHit(:179534)、
    //   PerformRaycastOnCanvas 被调 3 次、每次都新造一个(:179554)。
    // 营业态实测约 1.21ms/帧，其中绝大部分是 GraphicRaycaster.Raycast 本身的几何检测，
    // 本项只负责把每帧 6 次托管分配归零，不承诺帧率提升。
    //
    // 做法：CheckRaycast 是唯一入口（全文件无其它调用点），对它做一个 Prefix 整体替换，
    // 内部改用静态复用的 PointerEventData 与 List。语义边界：
    //   1) List 每次 Raycast 前 Clear()，Raycast 只往传入 List 里 Add；
    //   2) PointerEventData 只在 EventSystem.current 换人（场景切换）时重建，
    //      复用前把可写状态字段复原成 new PointerEventData(es) 的默认值 再写本帧坐标，
    //      因为每条射线通道只读位置，写回状态的只有 UGUI 自己；
    //   3) 命中判定与赋值表达式逐条照抄原版，包括 hoveringStoreUI 三态分支顺序；
    //   4) 任一开关关闭时 Prefix 返回 true，完全走原版路径，一次分配都不碰。
    internal static class StoreUIRaycast
    {
        // 容量 32：营业界面一次射线通常命中个位数，预先留够避免扩容。
        static readonly List<RaycastResult> Hits = new List<RaycastResult>(32);

        static PointerEventData _pointer;
        static EventSystem _pointerOwner;
        static long _calls;

        internal static long Calls { get { return _calls; } }

        // 0.1.97：鼠标静止时整段跳过。射线检测是纯几何计算（实测 1.21ms/帧），
        // 鼠标不动时同一坐标的命中结论不变，除非 UI 在这期间增删——用 5Hz 保底覆盖那种情况。
        static Vector2 _lastMouse;
        static bool _hasMouse;
        static float _gateNext;
        internal static long GateCalls;
        internal static long GateSkips;
        const float GateInterval = 0.2f;
        static float _nextLog;

        internal static bool ShouldSkipMouseIdle()
        {
            GateCalls++;
            Vector2 p = Input.mousePosition;
            float now = Time.unscaledTime;
            // 0.1.98：gate 此前没有输出，无法确认是否生效。首次被调用即证明 Prefix 装上了，之后 45s 打一次计数。
            if (GateCalls == 1L) PerfDoctorMod.Log("raycast gate: 首次命中，pool+gate 已生效");
            if (now >= _nextLog)
            {
                _nextLog = now + 45f;
                PerfDoctorMod.Log("raycast gate: calls=" + GateCalls + " skips=" + GateSkips);
            }
            bool moved = !_hasMouse || p.x != _lastMouse.x || p.y != _lastMouse.y;
            _hasMouse = true;
            _lastMouse = p;
            if (moved)
            {
                _gateNext = now + GateInterval;
                return false;
            }
            if (now < _gateNext)
            {
                GateSkips++;
                return true;
            }
            _gateNext = now + GateInterval;
            return false;
        }

        internal static void CheckRaycast(StoreUIManager m)
        {
            if ((object)m == null) return;
            _calls++;
            Vector2 position = Input.mousePosition;
            PointerEventData pointerData = GetPointer(position);

            int num = DockCanvasVerdict(pointerData);
            if (num != 0)
            {
                m.hoveringStoreUI = num > 0;
            }
            else if (RaisedFloatingWindowHit(pointerData))
            {
                m.hoveringStoreUI = false;
            }
            else if (PerformRaycastOnCanvas(m.primaryCanvas, pointerData))
            {
                m.hoveringStoreUI = true;
            }
            else if (PerformRaycastOnCanvas(m.secondaryCanvas, pointerData))
            {
                m.hoveringStoreUI = true;
            }
            else if (PerformRaycastOnCanvas(m.additionalCanvas, pointerData))
            {
                m.hoveringStoreUI = true;
            }
            else
            {
                m.hoveringStoreUI = false;
            }
        }

        static PointerEventData GetPointer(Vector2 pos)
        {
            EventSystem es = EventSystem.current;
            if ((object)_pointer == null || (object)_pointerOwner != (object)es)
            {
                _pointer = new PointerEventData(es);
                _pointerOwner = es;
            }
            // 复原构造后的默认状态，再写本帧坐标：原版每帧都是全新对象，
            // 复用必须显式清掉上一帧可能被写脏的交互字段。
            _pointer.position = pos;
            _pointer.delta = Vector2.zero;
            _pointer.pressPosition = Vector2.zero;
            _pointer.clickTime = 0f;
            _pointer.clickCount = 0;
            _pointer.scrollDelta = Vector2.zero;
            _pointer.dragging = false;
            _pointer.eligibleForClick = false;
            _pointer.pointerId = -1;
            _pointer.button = PointerEventData.InputButton.Left;
            return _pointer;
        }

        // 原版 DockCanvasVerdict(:179494)：停靠栏画布上命中商店界面返回 1、命中节点返回 -1。
        static int DockCanvasVerdict(PointerEventData pointerData)
        {
            Canvas dockCanvas = LetterboxManager.DockCanvas;
            if ((object)dockCanvas == null) return 0;
            GraphicRaycaster raycaster = dockCanvas.GetComponent<GraphicRaycaster>();
            if ((object)raycaster == null) return 0;

            Hits.Clear();
            raycaster.Raycast(pointerData, Hits);
            for (int i = 0; i < Hits.Count; i++)
            {
                GameObject go = Hits[i].gameObject;
                if ((object)go == null) continue;
                if (go.GetComponentInParent<StoreUI>() != null) return 1;
                if (go.GetComponent<TreeNodeRender>() != null) return -1;
            }
            return 0;
        }

        // 原版 RaisedFloatingWindowHit(:179522)：悬浮窗画布上命中节点即视为压在窗口上。
        internal static bool Faulted;

        static bool RaisedFloatingWindowHit(PointerEventData pointerData)
        {
          try
          {
                Canvas raisedCanvas = UIFamilyLayer.RaisedCanvas;
                if ((object)raisedCanvas == null) return false;
                if (!raisedCanvas.gameObject.activeInHierarchy) return false;
                GraphicRaycaster raycaster = raisedCanvas.GetComponent<GraphicRaycaster>();
                if ((object)raycaster == null) return false;

                Hits.Clear();
                raycaster.Raycast(pointerData, Hits);
                for (int i = 0; i < Hits.Count; i++)
                {
                    GameObject go = Hits[i].gameObject;
                    if ((object)go == null) continue;
                    if (go.GetComponent<TreeNodeRender>() != null) return true;
                }
                return false;
          }
          catch (System.Exception e)
          {
            Faulted = true;
            PerfDoctorMod.Log("raycast: RaisedFloatingWindowHit 异常，已永久交还原版 " + e);
            return false;
          }
        }

        // 原版 PerformRaycastOnCanvas(:179546)：缺 GraphicRaycaster 时打原版同样的错误。
        static bool PerformRaycastOnCanvas(Canvas canvas, PointerEventData pointerData)
        {
            if ((object)canvas == null) return false;
            GraphicRaycaster raycaster = canvas.GetComponent<GraphicRaycaster>();
            if ((object)raycaster == null)
            {
                Debug.LogError("No GraphicRaycaster found on the Canvas.");
                return false;
            }

            Hits.Clear();
            raycaster.Raycast(pointerData, Hits);
            for (int i = 0; i < Hits.Count; i++)
            {
                GameObject go = Hits[i].gameObject;
                if ((object)go == null) continue;
                if (go.GetComponentInParent<StoreUI>() != null) return true;
            }
            return false;
        }
    }

    [HarmonyPatch(typeof(StoreUIManager), "CheckRaycast", new System.Type[] { })]
    internal static class PStoreUICheckRaycast
    {
        static bool Prefix(StoreUIManager __instance)
        {
            if (!Config.RaycastPoolOn) return true;
            if (StoreUIRaycast.Faulted) return true;
            if ((object)__instance == null) return true;
            try
            {
                // 0.1.108：拖拽/按住期间一律交还原版。
                // 悬停判定被 gate 跳过时 hoveringStoreUI 会停在上一帧的值，
                // 而它是「落点接受 / StartDrag」的输入之一 —— 拖原料进酒台雪克杯时
                // 读到陈旧值就静默判失败（无异常无日志），表现为「拖不进去、键盘正常」。
                bool dragging = (object)ItemMouseDragHandler.current != null;
                if (dragging || Input.GetMouseButton(0)) return true;
                if (Config.RaycastGateOn && StoreUIRaycast.ShouldSkipMouseIdle()) return false;
                StoreUIRaycast.CheckRaycast(__instance);
                return false;
            }
            catch (System.Exception e)
            {
                StoreUIRaycast.Faulted = true;
                PerfDoctorMod.Log("raycast: CheckRaycast 异常，已永久交还原版 " + e);
                return true;
            }
        }
    }
}
