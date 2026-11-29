using System;
using System.Reflection;
using HarmonyLib;

namespace SephPlanner.Plugin
{
    /// <summary>
    /// 패널 이동 모드에서는 ESC 가 이동 취소다. 그런데 게임의 <c>UIInputModule.Update</c> 는 컨트롤 스택이
    /// 비어 있으면 같은 ESC 로 일시정지 창을 연다. 이동 모드는 창이 아니라 스택에 오르지 않는다.
    ///
    /// <c>UIManager.SetAllowPausePanelOpening</c> 으로 막지 않는 까닭: 게임은 보스 연출 등에서 그 값을
    /// 겹겹이 세는 것 없이 켜고 끄므로, 우리가 되켜면 게임이 그사이 막아 둔 것까지 풀어 버린다.
    /// 그 값의 getter 는 자동 속성이라 Mono 가 호출처에 인라인해 패치가 듣지 않을 수 있다.
    /// </summary>
    internal static class MovePauseGuard
    {
        private static bool _moving;
        private static int _releasedFrame = -1;

        /// <summary>
        /// 이동을 끝낸 프레임까지 막는다. 우리 Update 가 게임의 <c>UIInputModule.Update</c> 보다 먼저 돌면
        /// ESC 로 이동을 끝낸 뒤에 같은 ESC 가 그쪽에 닿는다.
        /// </summary>
        public static void SetMoving(bool moving)
        {
            if (_moving && !moving) _releasedFrame = UnityEngine.Time.frameCount;
            _moving = moving;
        }

        public static void Install(Harmony harmony, Action<object> warn)
        {
            var target = typeof(UIBase).GetMethod(
                "Open", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
            if (target == null)
            {
                warn("게임의 UIBase.Open 을 찾지 못했습니다. 패널 이동을 ESC 로 취소하면 일시정지 창이 함께 열릴 수 있습니다.");
                return;
            }

            try
            {
                harmony.Patch(target, prefix: new HarmonyMethod(typeof(MovePauseGuard), nameof(Prefix)));
            }
            catch (Exception ex)
            {
                warn("패널 이동 중 일시정지 가드를 걸지 못했습니다: " + ex);
            }
        }

        private static bool Prefix(UIBase __instance) =>
            !(__instance is UI_PausePanel && (_moving || UnityEngine.Time.frameCount == _releasedFrame));
    }
}
