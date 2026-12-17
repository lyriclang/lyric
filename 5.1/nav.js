// On a narrow window the side navigation is a bar; its button opens the links as a box. Without
// this script the box stays open. Also enables Copy buttons on code blocks.
(function () {
  var nav = document.querySelector(".sidebar");
  if (nav) {
    var button = nav.querySelector(".contents-toggle");
    if (button) {
      button.hidden = false;
      button.addEventListener("click", function () {
        var open = nav.classList.toggle("open");
        button.setAttribute("aria-expanded", open ? "true" : "false");
      });
    }
  }

  var copyButtons = document.querySelectorAll(".code-block .copy-code");
  copyButtons.forEach(function (btn) {
    var block = btn.closest(".code-block");
    var code = block && block.querySelector("pre code");
    if (!code) return;
    btn.hidden = false;
    var timer = null;
    btn.addEventListener("click", function () {
      var text = code.textContent || "";
      var done = function () {
        btn.textContent = "Copied";
        if (timer) clearTimeout(timer);
        timer = setTimeout(function () { btn.textContent = "Copy"; }, 1500);
      };
      if (navigator.clipboard && navigator.clipboard.writeText) {
        navigator.clipboard.writeText(text).then(done).catch(function () {});
      } else {
        var area = document.createElement("textarea");
        area.value = text;
        area.setAttribute("readonly", "");
        area.style.position = "fixed";
        area.style.opacity = "0";
        document.body.appendChild(area);
        area.select();
        try { if (document.execCommand("copy")) done(); } catch (e) {}
        document.body.removeChild(area);
      }
    });
  });
})();
