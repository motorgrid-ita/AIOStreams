// The app replaces `__APP__` before the page runs this.
(() => {
  const port = window.aiostreamsHost;
  const hear = aiostreamsBridge.start({
    facts: {
      protocol: 2,
      platform: 'tizen',
      tv: true,
      player: { features: ['audio', 'anyFormat', 'miniPlayer'], options: [] },
      renderer: { active: true, choice: false },
      findsServers: true,
      ...__APP__,
    },
    send: (message) => port.postMessage(JSON.stringify(message)),
  });
  if (hear) {
    port.onmessage = (event) => hear(event.data);
    // Local to the isolated diagnostic TPK. No interaction, network or changes to playback.
    let panel;
    window.aiostreamsApp.subscribe((message) => {
      if (message.type !== 'audio-diagnostic-overlay') return;
      if (!message.text) {
        panel?.remove();
        panel = undefined;
        return;
      }
      if (!document.body) return;
      if (!panel) {
        panel = document.createElement('div');
        panel.id = 'aio-audio-diagnostic-overlay';
        panel.style.cssText = 'position:fixed;top:3vh;right:3vw;z-index:2147483647;'
          + 'max-width:54vw;max-height:90vh;padding:14px 20px;background:#111;color:#fff;'
          + 'border:2px solid #ddd;border-radius:12px;box-shadow:0 3px 16px #0009;'
          + 'font:600 max(15px,1.2vw)/1.28 sans-serif;white-space:pre-wrap;'
          + 'overflow-wrap:anywhere;pointer-events:none;text-align:left;';
        document.body.appendChild(panel);
      }
      panel.textContent = 'AUDIO TEST · TIZEN\n' + message.text;
    });
  }
})();
