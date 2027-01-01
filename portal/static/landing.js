(() => {
  const $ = selector => document.querySelector(selector)
  const all = selector => [...document.querySelectorAll(selector)]
  const url = new URL(location.href)
  const pref = 'space.language'
  let stored
  try { stored = localStorage.getItem(pref) } catch {}
  const initial = [url.searchParams.get('lang'), stored].find(l => ['ru', 'en'].includes(l))
  let lang = initial || (navigator.language.startsWith('ru') ? 'ru' : 'en')
  let installer = 'Space.exe'
  let screen = 'files'
  const translations = all('[data-en],[data-label]').map(el => {
    const attr = el.hasAttribute('data-label') ? 'aria-label' : el.tagName === 'META' ? 'content' : ''
    return {el, attr, ru:attr ? el.getAttribute(attr) : el.textContent, en:el.dataset.en || el.dataset.label}
  })

  function show(view) {
    screen = view
    const picture = name => 'view-' + name + '-' + lang + '.png'
    $('.frame').dataset.screen = view
    const name = view === 'backup' ? 'backup' : 'files'
    $('#mobile-product').srcset = picture('mobile-' + name)
    $('#product').src = picture(name)
    $('#card').hidden = view !== 'tray'
    $('#card').src = picture('tray')
    $('#welcome').src = picture('welcome')
    $('#product').alt = view === 'tray' ? '' : $('[data-view="' + view + '"]').textContent
    $('#card').alt = $('[data-view="tray"]').textContent
    $('#welcome').alt = $('.setup h2').textContent
    for (const b of all('[data-view]')) b.setAttribute('aria-pressed', b.dataset.view === view)
  }

  const actions = $('.actions')
  const download = actions.querySelector('[data-download]')
  const web = actions.querySelector('[data-drive]')
  const mobile = matchMedia('(max-width:620px)')
  function primaryAction() {
    const first = mobile.matches ? web : download
    const second = mobile.matches ? download : web
    actions.prepend(first)
    first.classList.replace('secondary', 'main')
    second.classList.replace('main', 'secondary')
  }
  mobile.addEventListener('change', primaryAction)
  primaryAction()

  const statement = $('.statement')
  const reduced = matchMedia('(prefers-reduced-motion: reduce)')
  let queued = false
  function highlight() {
    queued = false
    const box = statement.getBoundingClientRect()
    const progress = reduced.matches ? 1 : (innerHeight * .88 - box.top) / (box.height + innerHeight * .17)
    const words = statement.children
    for (let i = 0; i < words.length; i++) words[i].classList.toggle('lit', i < progress * words.length)
  }
  function queue() {
    if (!queued) requestAnimationFrame(highlight)
    queued = true
  }
  function render() {
    document.documentElement.lang = lang
    for (const entry of translations) {
      if (entry.attr) entry.el.setAttribute(entry.attr, entry[lang])
      else entry.el.textContent = entry[lang]
    }
    const label = lang === 'ru' ? 'English' : '\u0420\u0443\u0441\u0441\u043a\u0438\u0439'
    $('.lang').title = label
    $('.lang').setAttribute('aria-label', label)
    $('.lang span').textContent = lang === 'ru' ? 'EN' : 'RU'
    const drive = document.body.dataset.server || './'
    for (const a of all('[data-drive]')) a.href = drive + '?lang=' + lang + '#files'
    for (const a of all('[data-download]')) a.href = installer === 'Space.exe' ? drive + installer : installer
    const words = statement.textContent.split(' ')
    statement.replaceChildren()
    for (const word of words) {
      const span = document.createElement('span')
      span.textContent = word
      statement.append(span, ' ')
    }
    show(screen)
    queue()
  }
  $('.lang').onclick = () => {
    lang = lang === 'en' ? 'ru' : 'en'
    url.searchParams.set('lang', lang)
    url.hash = location.hash
    try { localStorage.setItem(pref, lang) } catch {}
    try { history.replaceState(null, '', url) } catch {}
    render()
  }
  for (const b of all('[data-view]')) b.onclick = () => show(b.dataset.view)
  for (const b of all('[data-route]')) b.onclick = () => {
    for (const item of all('[data-route]')) item.setAttribute('aria-pressed', b === item)
    const server = b.dataset.route === 'server'
    $('#invite').hidden = $('#welcome').hidden = server
    $('#server').hidden = $('.terminal').hidden = !server
  }
  const burger = $('.burger')
  function menu(open) {
    burger.setAttribute('aria-expanded', open)
    document.body.classList.toggle('menu', open)
  }
  burger.onclick = () => menu(!document.body.classList.contains('menu'))
  for (const a of all('header a')) a.addEventListener('click', () => menu(false))
  addEventListener('keydown', e => {
    if (e.key === 'Escape' && document.body.classList.contains('menu')) {
      menu(false)
      burger.focus()
    }
  })
  addEventListener('resize', () => { if (innerWidth > 800) menu(false); queue() })
  addEventListener('scroll', queue, {passive:true})
  reduced.addEventListener('change', queue)
  render()
  if (!document.body.dataset.server && location.protocol === 'https:') {
    fetch('Space.exe', {method:'HEAD'}).then(response => {
      if (response.status !== 404) return
      installer = 'https://github.com/1atex/Space/releases/latest'
      for (const a of all('[data-download]')) a.href = installer
    }).catch(() => {})
  }
})()
