chrome.runtime.onMessage.addListener((message, sender, reply) => {
  if (sender.origin !== 'https://queued-tablet-2f9v.here.now' || sender.frameId !== 0 ||
      !['read','stop'].includes(message.action)) return;
  chrome.runtime.sendNativeMessage('local.happy.reader', message, response => {
    reply(chrome.runtime.lastError ? {error: chrome.runtime.lastError.message} : response);
  });
  return true;
});
