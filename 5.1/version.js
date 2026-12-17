// The version switcher. The site's versions are listed beside the version directories, in
// versions.json: [{ "name": "dev", "path": "dev/" }, …], each path relative to the site root.
// Preserves the current sub-path across version switches and falls back to the target version's
// root if the target page does not exist. Without the list, or without scripts, the header shows
// this version's name alone.
(function () {
  var root = document.documentElement;
  var dataRoot = root.getAttribute("data-root") || "./";
  var current = root.getAttribute("data-version");
  var isLegacy = current && current.indexOf("Legacy") !== -1;
  var versionRoot = new URL(dataRoot, location.href);
  var siteRoot = isLegacy ? versionRoot : new URL("../", versionRoot);
  var base = siteRoot.href;
  var label = document.getElementById("version");
  if (!label || !window.fetch) return;
  fetch(base + "versions.json")
    .then(function (response) {
      if (!response.ok) throw new Error("no version list");
      return response.json();
    })
    .then(function (versions) {
      if (!Array.isArray(versions) || versions.length === 0) return;
      var select = document.createElement("select");
      select.className = "version";
      select.setAttribute("aria-label", "Version");
      versions.forEach(function (v) {
        var option = document.createElement("option");
        option.value = v.path;
        option.textContent = v.name;
        if (v.name === current) option.selected = true;
        select.appendChild(option);
      });
      select.addEventListener("change", function () {
        var targetRoot = new URL(select.value, base).href;
        var subPath = "";
        if (!isLegacy && select.value !== "legacy/" && location.pathname.indexOf(versionRoot.pathname) === 0) {
          subPath = location.pathname.slice(versionRoot.pathname.length);
        }
        if (!subPath) {
          location.href = targetRoot;
          return;
        }
        var probe = new URL(subPath, targetRoot).href;
        var candidate = probe + location.search + location.hash;
        fetch(probe, { method: "HEAD" })
          .then(function (resp) {
            if (resp.status === 405) return fetch(probe);
            return resp;
          })
          .then(function (resp) {
            location.href = resp.ok ? candidate : targetRoot;
          })
          .catch(function () {
            location.href = targetRoot;
          });
      });
      label.replaceWith(select);
    })
    .catch(function () { /* the name alone stays */ });
})();
