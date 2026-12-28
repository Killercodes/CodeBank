(() => {
  "use strict";

  const THEMES = ["light", "dark", "matrix", "blue", "amber", "claude"];
  const STORAGE_KEY = "gh-theme";
  const LABELS = {
    light: "Theme: Light",
    dark: "Theme: Dark",
    matrix: "Theme: Matrix",
    blue: "Theme: Ocean",
    amber: "Theme: Amber",
    claude: "Theme: Claude"
  };

  function normalizeTheme(theme) {
    return THEMES.includes(theme) ? theme : "light";
  }

  function getSavedTheme() {
    try {
      const saved = localStorage.getItem(STORAGE_KEY);
      return THEMES.includes(saved) ? saved : "light";
    } catch (_) {
      return "light";
    }
  }

  function applyTheme(theme) {
    const next = normalizeTheme(theme);
    document.documentElement.setAttribute("data-theme", next);
    try {
      localStorage.setItem(STORAGE_KEY, next);
    } catch (_) { }

    const btn = document.getElementById("themeBtn");
    if (btn) btn.textContent = LABELS[next] || "Theme";
    return next;
  }

  function toggleTheme() {
    const current = normalizeTheme(document.documentElement.getAttribute("data-theme"));
    const idx = THEMES.indexOf(current);
    const next = THEMES[(idx + 1) % THEMES.length];
    return applyTheme(next);
  }

  function initTheme() {
    applyTheme(getSavedTheme());
    const btn = document.getElementById("themeBtn");
    if (btn) btn.addEventListener("click", toggleTheme);
  }

  window.CodeBankTheme = { THEMES, getSavedTheme, applyTheme, toggleTheme, initTheme };
  window.initTheme = initTheme;
  window.toggleTheme = toggleTheme;
  window.applyTheme = applyTheme;
  window.getSavedTheme = getSavedTheme;
})();
