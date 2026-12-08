(() => {
  const form=document.getElementById('adminLogin'),key=document.getElementById('adminKey'),
    button=document.getElementById('signIn'),error=document.getElementById('error');
  window.PgDataHubI18n.translate();
  form.addEventListener('submit', async event => {
    event.preventDefault();
    if(button.disabled)return;
    button.disabled=true;error.textContent='';
    try {
      const response=await fetch('session',{method:'POST',credentials:'same-origin',
        headers:{'Content-Type':'application/json'},body:JSON.stringify({apiKey:key.value})});
      key.value='';
      if(!response.ok){
        error.textContent=window.PgDataHubI18n.t(response.status===429
          ? 'Too many requests. Try again later.' : 'Invalid administrator credential.');
        return;
      }
      window.location.replace('./');
    } catch {
      error.textContent=window.PgDataHubI18n.t('Cannot reach the server.');
    } finally {button.disabled=false;}
  });
})();
