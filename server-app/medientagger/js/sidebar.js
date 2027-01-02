/**
 * Media Tagger - "Media Tagger" tab in the Files sidebar. Plain JavaScript, no build step, no packages.
 *
 * Registration: Nextcloud 33's Files app (@nextcloud/files v4) keeps its sidebar tabs in the global Map
 * window._nc_files_scope.v4_0.filesSidebarTabs (id -> tab); it renders a tab as the custom element named by tagName and
 * sets the properties node (the file), folder, view and active. registerSidebarTab() of the library validates the tab
 * first - this file writes into the Map itself, so it keeps those rules itself (id, tagName pattern, SVG icon; tested).
 *
 * Texts and addresses come from the server (initial state "medientagger"/"sidebar", translated there). Everything is
 * put into the page with textContent - tags, the description and the image text are user/AI content and are never
 * parsed as HTML. Every tag can be removed here, added tags are the user's own, description and image text are
 * read-only (the description, one sentence about what the image shows, above the image text).
 */
(function (root) {
	'use strict'

	const TAB_ID = 'medientagger'
	const TAG_NAME = 'medientagger-files-sidebar-tab'
	// own drawing: a tag outline with a hole (currentColor follows Nextcloud's theme)
	const ICON = '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 24 24"><path d="M3 3h8l10 10-8 8L3 11z" fill="none" '
		+ 'stroke="currentColor" stroke-width="2" stroke-linejoin="round"/><circle cx="7.5" cy="7.5" r="1.5" fill="currentColor"/></svg>'

	/** The file id of a @nextcloud/files Node (number fileid, or the id string), or null. */
	function fileIdOf(node) {
		if (!node) {
			return null
		}
		const id = Number.isInteger(node.fileid) ? node.fileid : Number(node.id)
		return Number.isSafeInteger(id) && id > 0 ? id : null
	}

	function tabDefinition(texts) {
		return {
			id: TAB_ID,
			displayName: texts.tabName,
			iconSvgInline: ICON,
			order: 90,
			tagName: TAG_NAME,
			// tags exist only for files (the server rejects folders)
			enabled: (context) => !!(context && context.node && context.node.type === 'file'),
		}
	}

	/** Adds the tab to the Files app's registry (creating it if this script runs first); keeps an existing entry. */
	function register(win, texts) {
		win._nc_files_scope ??= {}
		win._nc_files_scope.v4_0 ??= {}
		const scope = win._nc_files_scope.v4_0
		scope.filesSidebarTabs ??= new Map()
		if (!scope.filesSidebarTabs.has(TAB_ID)) {
			scope.filesSidebarTabs.set(TAB_ID, tabDefinition(texts))
		}
		return scope.filesSidebarTabs
	}

	/** The first character a tag may not contain, or null - only to name it: whether a tag is valid, the server decides. */
	function invalidChar(tag) {
		const m = /[^\p{L}\p{N} -]/u.exec(tag)
		return m ? m[0] : null
	}

	function withQuery(url, key, value) {
		return url + (url.includes('?') ? '&' : '?') + encodeURIComponent(key) + '=' + encodeURIComponent(String(value))
	}

	/**
	 * The tab's logic for one element.
	 * @param {object} view  showTags(list), showDescription(text|null), showText(text|null), message(text), setBusy(bool),
	 *   clearInput(), showAppHint(bool), showRemoveHint(bool), inputError(text; '' = none, lines split by \n),
	 *   showAdd(bool): the field to add a tag, only for a file that is there; showRemoved(tag|null): the offer to add a
	 *   removed tag back (as an own tag)
	 *   list entries: {tag, ai, title, removeLabel}
	 * @param {object} deps  request(method, url, body?) -> Promise<{status, data}>
	 * @param {object} texts translated texts; urls: {file, add, remove}
	 * @param {object} options {hasToken}: without a token an empty tab names the Windows app
	 */
	function createPanel(view, deps, texts, urls, options) {
		const noToken = !!options && options.hasToken === false
		const state = { fileId: null, seq: 0, busy: false, removed: null }

		function offerBack(tag) {
			state.removed = tag
			view.showRemoved(tag)
		}

		function failure(status) {
			if (status === 404) {
				return texts.notAvailable
			}
			if (status === 400) {
				return texts.invalidTag
			}
			if (status === 429) {
				return texts.rate
			}
			return texts.failed
		}

		/** What went wrong with an added tag, for the line under the field. */
		function addFailure(status, tag) {
			const ch = status === 400 ? invalidChar(tag) : null
			return ch === null ? failure(status) : texts.invalidChar.replace('{char}', () => ch) + '\n' + texts.invalidTag
		}

		function show(info) {
			const tags = Array.isArray(info.tags) ? info.tags : []
			view.showTags(tags.filter((t) => t && typeof t.tag === 'string').map((t) => ({
				tag: t.tag,
				ai: t.source === 'ai',
				title: t.source === 'ai' ? texts.sourceAi : texts.sourceManual,
				removeLabel: String(texts.remove).replace('{tag}', () => t.tag),
			})))
			view.showDescription(typeof info.description === 'string' && info.description !== '' ? info.description : null)
			view.showText(typeof info.text === 'string' && info.text !== '' ? info.text : null)
			view.message(tags.length === 0 ? texts.noTags : '')
			view.showAppHint(tags.length === 0 && noToken)
			view.showRemoveHint(tags.some((t) => t && t.source === 'ai'))
			view.showAdd(true)
		}

		/**
		 * One request for the current file; answers are ignored once another file is shown. A failure is shown by onError
		 * (status, 0 without an answer), else in the status line; a file that is gone always in the status line.
		 */
		async function send(method, url, body, onError) {
			const seq = ++state.seq
			const fileId = state.fileId
			state.busy = true
			view.setBusy(true)
			try {
				const r = await deps.request(method, url, body)
				if (seq !== state.seq || fileId !== state.fileId) {
					return null // stale: the user selected another file meanwhile
				}
				if (r.status !== 200 || !r.data || typeof r.data !== 'object') {
					if (r.status === 404) { // gone or no longer shared: show nothing of it (load() cleared already)
						view.showTags([])
						view.showDescription(null)
						view.showText(null)
						view.showRemoveHint(false)
						view.showAdd(false)
					}
					if (onError && r.status !== 404) {
						onError(r.status)
					} else {
						view.message(failure(r.status))
					}
					return null
				}
				show(r.data)
				return r.data
			} catch (e) {
				if (seq === state.seq) {
					if (onError) {
						onError(0)
					} else {
						view.message(texts.failed)
					}
				}
				return null
			} finally {
				if (seq === state.seq) {
					state.busy = false
					view.setBusy(false)
				}
			}
		}

		function load(fileId) {
			state.fileId = fileId
			view.showAppHint(false)
			view.showRemoveHint(false)
			view.inputError('')
			offerBack(null)
			view.showTags([])
			view.showDescription(null)
			view.showText(null)
			if (fileId === null) {
				state.seq++ // forget answers for the previous file
				view.showAdd(false)
				view.message(texts.notAvailable)
				return Promise.resolve(null)
			}
			view.message(texts.loading)
			return send('GET', withQuery(urls.file, 'fileId', fileId))
		}

		async function add(input) {
			const tag = String(input || '').trim()
			if (tag === '' || state.fileId === null || state.busy) {
				return null
			}
			view.inputError('')
			const data = await send('POST', urls.add, { fileId: state.fileId, tag }, (status) => view.inputError(addFailure(status, tag)))
			if (data !== null) {
				view.clearInput()
				offerBack(null)
			}
			return data
		}

		async function remove(tag) {
			if (state.fileId === null || state.busy) {
				return null
			}
			const data = await send('POST', urls.remove, { fileId: state.fileId, tag })
			if (data !== null) {
				offerBack(tag)
			}
			return data
		}

		/** The tag removed last comes back through the normal way to add: as an own tag (the AI does not set it again). */
		async function addBack() {
			if (state.removed === null || state.fileId === null || state.busy) {
				return null
			}
			const tag = state.removed
			const data = await send('POST', urls.add, { fileId: state.fileId, tag }, (status) => view.inputError(addFailure(status, tag)))
			if (data !== null) {
				offerBack(null)
			}
			return data
		}

		return { load, add, remove, addBack, state }
	}

	if (typeof module === 'object' && module.exports) {
		module.exports = { createPanel, register, tabDefinition, fileIdOf, TAB_ID, TAG_NAME, ICON }
		return
	}

	// ---- browser -----------------------------------------------------------------------------------------------

	/** Nextcloud's initial state: <input id="initial-state-<app>-<key>" value="base64(JSON)">. */
	function initialState(app, key) {
		const el = document.getElementById('initial-state-' + app + '-' + key)
		if (!el) {
			return null
		}
		try {
			const bytes = Uint8Array.from(atob(el.value), (c) => c.charCodeAt(0))
			return JSON.parse(new TextDecoder().decode(bytes))
		} catch (e) {
			return null
		}
	}

	function requestToken() {
		return (document.head && document.head.dataset.requesttoken) || (root.OC && root.OC.requestToken) || ''
	}

	async function request(method, url, body) {
		const headers = { requesttoken: requestToken(), 'OCS-APIRequest': 'true', Accept: 'application/json' }
		if (body !== undefined) {
			headers['Content-Type'] = 'application/json'
		}
		const response = await fetch(url, {
			method,
			credentials: 'same-origin',
			cache: 'no-store',
			headers,
			body: body === undefined ? undefined : JSON.stringify(body),
		})
		let data = null
		try {
			const json = await response.json()
			data = json && json.ocs ? json.ocs.data : null
		} catch (e) {
			data = null
		}
		return { status: response.status, data }
	}

	function el(tag, className, text) {
		const e = document.createElement(tag)
		if (className) {
			e.className = className
		}
		if (text !== undefined) {
			e.textContent = text
		}
		return e
	}

	const state = initialState('medientagger', 'sidebar')
	if (!state || !state.texts || !state.urls) {
		return
	}
	const texts = state.texts

	class MedientaggerTab extends HTMLElement {
		constructor() {
			super()
			this._node = null
			this._active = false
			this._loaded = undefined
			this._built = false
		}

		set node(node) {
			this._node = node
			this._maybeLoad()
		}

		get node() {
			return this._node
		}

		set active(active) {
			this._active = !!active
			this._maybeLoad()
		}

		get active() {
			return this._active
		}

		set folder(folder) {
			this._folder = folder
		}

		set view(view) {
			this._view = view
		}

		connectedCallback() {
			this._build()
			this._maybeLoad()
		}

		_build() {
			if (this._built) {
				return
			}
			this._built = true
			const box = el('div', 'medientagger-tab')
			// the Files app shows Nextcloud's own (shared) tags too: say that these are private
			const privacy = el('p', 'medientagger-hint', texts.privacyHint)
			this._tags = el('ul', 'medientagger-tags')
			this._tags.setAttribute('aria-label', texts.tabName)
			this._removeHint = el('p', 'medientagger-hint', texts.removeHint)
			this._removeHint.hidden = true
			this._removed = el('p', 'medientagger-removed')
			this._removed.setAttribute('role', 'status')
			this._removedText = el('span')
			this._backButton = el('button', '', texts.addBack)
			this._backButton.type = 'button'
			this._backButton.addEventListener('click', () => this._panel.addBack())
			this._removed.append(this._removedText, ' ', this._backButton)
			this._removed.hidden = true
			const form = el('form', 'medientagger-add')
			this._input = el('input')
			this._input.type = 'text'
			this._input.maxLength = 64
			this._input.placeholder = texts.addLabel
			this._input.setAttribute('aria-label', texts.addLabel)
			this._addButton = el('button', 'primary', texts.addButton)
			this._addButton.type = 'submit'
			form.append(this._input, this._addButton)
			this._inputError = el('p', 'medientagger-message medientagger-error')
			this._inputError.setAttribute('role', 'alert')
			this._message = el('p', 'medientagger-message')
			this._message.setAttribute('role', 'status')
			this._message.setAttribute('aria-live', 'polite')
			this._appHint = el('div', 'medientagger-app-hint')
			const links = el('p', 'medientagger-links')
			const link = (text, href) => {
				const a = el('a', '', text)
				a.href = href
				a.target = '_blank'
				a.rel = 'noreferrer noopener'
				return a
			}
			links.append(link(texts.appLink, state.urls.windowsApp), ' · ', link(texts.settingsLink, state.urls.settings))
			this._appHint.append(el('p', 'medientagger-hint', texts.appHint), links)
			this._appHint.hidden = true
			this._descriptionBox = el('section', 'medientagger-text medientagger-description')
			this._descriptionBox.hidden = true
			this._description = el('p', 'medientagger-text-body')
			this._descriptionBox.append(el('h3', '', texts.descriptionTitle), this._description)
			this._textBox = el('section', 'medientagger-text')
			this._textBox.hidden = true
			this._text = el('p', 'medientagger-text-body')
			this._textBox.append(el('h3', '', texts.textTitle), this._text)
			box.append(privacy, this._tags, this._removed, this._removeHint, this._message, this._appHint, form, this._inputError, this._descriptionBox,
				this._textBox)
			this.replaceChildren(box)

			const view = {
				showTags: (list) => this._showTags(list),
				showDescription: (text) => {
					this._description.textContent = text || ''
					this._descriptionBox.hidden = !text
				},
				showText: (text) => {
					this._text.textContent = text || ''
					this._textBox.hidden = !text
				},
				message: (text) => {
					this._message.textContent = text || ''
				},
				setBusy: (busy) => {
					this._addButton.disabled = busy
					this._backButton.disabled = busy
					for (const b of this._tags.querySelectorAll('button')) {
						b.disabled = busy
					}
				},
				clearInput: () => {
					this._input.value = ''
				},
				showAppHint: (on) => {
					this._appHint.hidden = !on
				},
				showRemoveHint: (on) => {
					this._removeHint.hidden = !on
				},
				inputError: (text) => {
					this._inputError.textContent = text ? '✗ ' + text : ''
					this._input.setAttribute('aria-invalid', text ? 'true' : 'false')
				},
				showAdd: (on) => {
					form.hidden = !on
				},
				showRemoved: (tag) => {
					this._removedText.textContent = tag === null ? '' : texts.removedTag.replace('{tag}', () => tag)
					this._removed.hidden = tag === null
				},
			}
			this._panel = createPanel(view, { request }, texts, state.urls, { hasToken: state.hasToken })
			form.addEventListener('submit', (e) => {
				e.preventDefault()
				this._panel.add(this._input.value)
			})
		}

		_showTags(list) {
			const items = list.map((t) => {
				const li = el('li', 'medientagger-chip' + (t.ai ? ' medientagger-chip-ai' : ''))
				li.title = t.title
				li.append(el('span', 'medientagger-chip-text', t.tag))
				if (t.ai) {
					li.append(el('span', 'medientagger-chip-mark', texts.aiMark))
				}
				const x = el('button', 'medientagger-chip-remove', '✕')
				x.type = 'button'
				x.title = t.removeLabel
				x.setAttribute('aria-label', t.removeLabel)
				x.addEventListener('click', () => this._panel.remove(t.tag))
				li.append(x)
				return li
			})
			this._tags.replaceChildren(...items)
		}

		_maybeLoad() {
			if (!this.isConnected || !this._active || !this._built) {
				return
			}
			const id = fileIdOf(this._node)
			if (id !== this._loaded) {
				this._loaded = id
				this._panel.load(id)
			}
		}
	}

	if (!root.customElements.get(TAG_NAME)) {
		root.customElements.define(TAG_NAME, MedientaggerTab)
	}
	register(root, texts)
})(typeof window !== 'undefined' ? window : globalThis)
