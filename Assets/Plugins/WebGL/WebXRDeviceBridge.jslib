mergeInto(LibraryManager.library, {
  GRL_IsMobileOrTouchBrowser: function () {
    try {
      var ua = (typeof navigator !== "undefined" && navigator.userAgent) ? navigator.userAgent : "";
      var maxTouch = (typeof navigator !== "undefined" && typeof navigator.maxTouchPoints === "number")
        ? navigator.maxTouchPoints
        : 0;
      var platform = (typeof navigator !== "undefined" && navigator.platform) ? navigator.platform : "";

      // 1. Coarse pointer + multi-touch capability (phones, tablets, touch webviews)
      var coarseTouch = maxTouch > 0
        && typeof window !== "undefined"
        && typeof window.matchMedia === "function"
        && window.matchMedia("(pointer: coarse)").matches;

      // 2. Classic mobile / tablet User-Agent match
      var uaMobile = /Android|iPhone|iPad|iPod|Mobile/i.test(ua);

      // 3. Modern iPadOS 13+ spoofing macOS desktop Safari ("MacIntel" with >1 touch points)
      var ipadDesktopSpoof = platform === "MacIntel" && maxTouch > 1;

      return (coarseTouch || uaMobile || ipadDesktopSpoof) ? 1 : 0;
    } catch (e) {
      return 0;
    }
  },

  GRL_LockBrowserTouchGestures: function () {
    try {
      if (typeof document === "undefined") return;

      var applyLock = function (el) {
        if (!el || !el.style) return;
        el.style.touchAction = "none";
        el.style.userSelect = "none";
        el.style.webkitUserSelect = "none";
        el.style.overscrollBehavior = "none";
      };

      var canvas = document.querySelector("#unity-canvas") || document.querySelector("canvas");
      applyLock(canvas);
      applyLock(document.body);
      applyLock(document.documentElement);
    } catch (e) {
      // Non-fatal in restricted browser contexts
    }
  }
});
