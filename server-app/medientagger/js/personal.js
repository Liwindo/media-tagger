/**
 * Media Tagger - personal settings. Plain JavaScript, no build step, no packages.
 *
 * Every text comes translated from the server (data attributes of #medientagger-settings, or the JSON answers) and is
 * shown with textContent only - nothing is ever parsed as HTML.
 *
 * SECURITY: a token appears only in the answer to "Create token" and is only put into
 * the token field. It is not stored anywhere (no storage, no cookie, no URL) and the field is cleared when a token is
 * revoked; after leaving the page nothing can show it again. The list of PCs holds only names and times.
 * When Nextcloud asks for the password before a change (HTTP 403 without a message of the app), the page asks for it
 * next to the button, sends it only to Nextcloud's own confirmation route (the address comes from the server) and
 * forgets it at once; then it repeats the change once.
 *
 * The logic is createSettings(view, deps) so it can be tested with node --test (tests/js); the bottom part wires it to
 * the browser.
 */
(function (root) {
	'use strict'

	const TOKEN_FORMAT = /^medientagger_[A-Za-z0-9_-]{43}$/
	const MAX_NAME = 64

	/** A device of the status as the page shows it, or null when the answer is malformed. */
	function device(d) {
		if (!d || typeof d !== 'object' || !Number.isInteger(d.id) || d.id <= 0) {
			return null
		}
		return {
			id: d.id,
			name: String(d.name || ''),
			named: d.named === true,
			details: String(d.details || ''),
			ai: String(d.ai || ''),
		}
	}

	/** The name as the server stores it: trimmed, inner white space as one space; null when empty or too long. */
	function cleanName(name) {
		const clean = String(name == null ? '' : name).replace(/\s+/g, ' ').trim()
		return clean === '' || Array.from(clean).length > MAX_NAME ? null : clean
	}

	/** The URL of one token: the token route plus "/<id>", before the query. */
	function tokenUrl(base, id) {
		const q = base.indexOf('?')
		return q < 0 ? base + '/' + id : base.slice(0, q) + '/' + id + base.slice(q)
	}

	/** The app's own reason in an answer (a refusal of the app itself carries one; Nextcloud's password check does not). */
	function reason(data) {
		return data && typeof data === 'object' && typeof data.message === 'string' && data.message !== '' ? data.message : null
	}

	/**
	 * @param {object} view
	 *   view.el(id)  -> element with textContent, hidden, value, disabled, className (ids without the "medientagger-" prefix)
	 *   view.text(key) -> translated text from the data attributes (confirmRevoke, msgFailed, ...)
	 *   view.url(key)  -> "token" | "aiData"
	 *   view.showDevices(devices, newIds) -> shows the list of PCs (id, name, named, details, ai); newIds: ids to mark as new
	 *   view.devices -> the initial list (from the page)
	 * @param {object} deps
	 *   deps.request(method, url, body) -> Promise<{status: number, data: any}>
	 *   deps.confirm(text) -> boolean
	 *   deps.askPassword(area, error) -> Promise<string|null> the password typed next to the area's button, null = cancelled
	 *   deps.checkPassword(password) -> Promise<number> HTTP status of Nextcloud's password confirmation
	 *   deps.copy(text) -> Promise
	 */
	function createSettings(view, deps) {
		const state = { devices: [], busy: false }

		/** A line under the buttons of one area ("token" or "ai"): "error", "success" or plain. */
		function message(area, text, kind) {
			const el = view.el(area + '-message')
			const mark = kind === 'error' ? '✗ ' : kind === 'success' ? '✓ ' : ''
			el.textContent = text ? mark + text : ''
			el.className = 'medientagger-message' + (text && kind ? ' medientagger-' + kind : '')
		}

		function failure(status) {
			if (status === 429) {
				return view.text('msgRate')
			}
			return view.text('msgFailed') // incl. 412 (request token expired: reload)
		}

		function showDevices(list, marked) {
			const before = new Set(state.devices.map((d) => d.id))
			state.devices = (Array.isArray(list) ? list : []).map(device).filter((d) => d !== null)
			view.showDevices(state.devices, marked ? state.devices.map((d) => d.id).filter((id) => !before.has(id)) : [])
		}

		function applyStatus(s, markNew) {
			if (!s || typeof s !== 'object') {
				return
			}
			view.el('token-status').textContent = String(s.tokenStatus || '')
			showDevices(s.devices, markNew)
			view.el('ai-status').textContent = String(s.aiDataStatus || '')
			view.el('remove-ai').hidden = s.hasAiData !== true
			view.el('ai-explain').hidden = s.hasAiData !== true
		}

		function hideToken() {
			view.el('token-value').value = ''
			view.el('new-token').hidden = true
			view.el('copied').hidden = true
		}

		function setBusy(busy) {
			state.busy = busy
			for (const id of ['create', 'remove-ai']) {
				view.el(id).disabled = busy
			}
		}

		/**
		 * One change; answers the JSON data, or null after showing what went wrong (the server's text if it sent one).
		 * Nextcloud's password check (403 without a reason) asks for the password and repeats the change once.
		 */
		async function send(area, method, url, body) {
			setBusy(true)
			try {
				let r = await deps.request(method, url, body)
				let wrong = ''
				let confirmed = false
				while (r.status === 403 && reason(r.data) === null && !confirmed) {
					const password = await deps.askPassword(area, wrong)
					if (password === null) {
						return null // cancelled: nothing changed, nothing to say
					}
					const check = await deps.checkPassword(password)
					if (check === 429) {
						message(area, view.text('msgRate'), 'error')
						return null
					}
					if (check !== 200) {
						wrong = view.text('msgPasswordWrong')
						continue
					}
					confirmed = true
					r = await deps.request(method, url, body)
				}
				const data = r.data && typeof r.data === 'object' ? r.data : null
				if (r.status !== 200 || data === null) {
					if (data !== null) {
						applyStatus(data.status, false)
					}
					message(area, reason(data) ?? failure(r.status), 'error')
					return null
				}
				return data
			} catch (e) {
				message(area, view.text('msgFailed'), 'error')
				return null
			} finally {
				setBusy(false)
			}
		}

		function find(id) {
			return state.devices.find((d) => d.id === id) || null
		}

		/** A token for another PC: the other tokens stay valid, so nothing to confirm. */
		async function createToken() {
			if (state.busy) {
				return
			}
			message('token', '')
			hideToken()
			const data = await send('token', 'POST', view.url('token'))
			if (data === null) {
				return
			}
			if (typeof data.token === 'string' && TOKEN_FORMAT.test(data.token)) {
				view.el('token-value').value = data.token
				view.el('new-token').hidden = false
			} else {
				message('token', view.text('msgFailed'), 'error')
			}
			applyStatus(data.status, true)
		}

		async function revokeToken(id) {
			const d = find(id)
			if (state.busy || d === null || !deps.confirm(view.text('confirmRevoke').replace('{name}', () => d.name))) {
				return
			}
			message('token', '')
			const data = await send('token', 'DELETE', tokenUrl(view.url('token'), d.id))
			if (data !== null) {
				hideToken()
				applyStatus(data.status, false)
				message('token', view.text('msgRevoked'), 'success')
			}
		}

		/** Renames a PC; answers true when the new name was stored (the view then leaves the edit mode). */
		async function renameToken(id, name) {
			const d = find(id)
			if (state.busy || d === null) {
				return false
			}
			const clean = cleanName(name)
			if (clean === null) {
				message('token', view.text('msgNameInvalid'), 'error')
				return false
			}
			message('token', '')
			const data = await send('token', 'PUT', tokenUrl(view.url('token'), d.id), { name: clean })
			if (data === null) {
				return false
			}
			applyStatus(data.status, false)
			return true
		}

		async function removeAiData() {
			if (state.busy || !deps.confirm(view.text('confirmRemove'))) {
				return
			}
			message('ai', '')
			const data = await send('ai', 'POST', view.url('aiData'))
			if (data !== null) {
				applyStatus(data.status, false)
				message('ai', String(data.message || ''), 'success')
			}
		}

		async function copyToken() {
			const token = view.el('token-value').value
			if (!token) {
				return
			}
			try {
				await deps.copy(token)
				view.el('copied').hidden = false
			} catch (e) {
				message('token', view.text('msgCopyFailed'), 'error')
			}
		}

		showDevices(view.devices, false)
		return { createToken, revokeToken, renameToken, removeAiData, copyToken, state }
	}

	if (typeof module === 'object' && module.exports) {
		module.exports = { createSettings, TOKEN_FORMAT, cleanName, tokenUrl }
		return
	}

	// ---- browser -----------------------------------------------------------------------------------------------

	function requestToken() {
		return (document.head && document.head.dataset.requesttoken) || (root.OC && root.OC.requestToken) || ''
	}

	/** The one request of the page: the session cookie, the CSRF token, JSON both ways, never from a cache. */
	function call(method, url, body, extraHeaders) {
		return fetch(url, {
			method,
			credentials: 'same-origin',
			cache: 'no-store',
			headers: { requesttoken: requestToken(), ...extraHeaders, Accept: 'application/json', 'Content-Type': 'application/json' },
			body: body === undefined ? undefined : JSON.stringify(body),
		})
	}

	/** A route of the app (OCS): answers {status, data} with the data inside Nextcloud's OCS envelope. */
	async function request(method, url, body) {
		const response = await call(method, url, body, { 'OCS-APIRequest': 'true' })
		let data = null
		try {
			const json = await response.json()
			data = json && json.ocs ? json.ocs.data : null
		} catch (e) {
			data = null
		}
		return { status: response.status, data }
	}

	/** Nextcloud's own password confirmation (a core route, not OCS): the HTTP status only. */
	async function checkPassword(url, password) {
		return (await call('POST', url, { password }, {})).status
	}

	function button(text, onClick, className) {
		const b = document.createElement('button')
		b.type = 'button'
		b.textContent = text
		if (className) {
			b.className = className
		}
		b.addEventListener('click', onClick)
		return b
	}

	function span(className, text) {
		const s = document.createElement('span')
		s.className = className
		s.textContent = text
		return s
	}

	/** The list of PCs: name, times, "Rename" (edits in the row) and "Revoke"; a new PC marked with a word, not only a colour. */
	function renderDevices(list, newIds, view, settings) {
		const ul = view.el('devices')
		ul.replaceChildren()
		for (const d of list) {
			const li = document.createElement('li')
			const isNew = newIds.includes(d.id)
			li.className = 'medientagger-device' + (isNew ? ' medientagger-new' : '')
			const details = () => span('medientagger-device-details', d.ai ? d.details + ' ' + d.ai : d.details)
			const show = () => {
				const title = document.createElement('span')
				title.className = 'medientagger-device-title'
				title.append(span('medientagger-device-name' + (d.named ? '' : ' medientagger-unnamed'), d.name))
				if (isNew) {
					title.append(span('medientagger-badge', view.text('newLabel')))
				}
				const rename = button(view.text('rename'), edit)
				const revoke = button(view.text('revoke'), () => settings().revokeToken(d.id), 'medientagger-danger')
				li.replaceChildren(title, details(), rename, revoke)
			}
			const edit = () => {
				const id = 'medientagger-name-' + d.id
				const label = document.createElement('label')
				label.className = 'medientagger-name-label'
				label.htmlFor = id
				label.textContent = view.text('nameLabel')
				const input = document.createElement('input')
				input.type = 'text'
				input.id = id
				input.maxLength = MAX_NAME
				input.value = d.named ? d.name : ''
				const save = async () => {
					if (!(await settings().renameToken(d.id, input.value))) {
						input.focus()
					}
				}
				input.addEventListener('keydown', (e) => {
					if (e.key === 'Enter') {
						e.preventDefault()
						save()
					} else if (e.key === 'Escape') {
						e.preventDefault()
						show()
					}
				})
				li.replaceChildren(label, input, button(view.text('save'), save, 'primary'), button(view.text('cancel'), show), details())
				input.focus()
			}
			show()
			ul.appendChild(li)
		}
	}

	/** Asks for the password next to the buttons of an area; answers the typed password, or null when cancelled. */
	function askPassword(view, area, error) {
		const box = view.el('password')
		const input = view.el('password-value')
		view.el(area + '-buttons').after(box)
		view.el('password-error').textContent = error ? '✗ ' + error : ''
		box.hidden = false
		input.value = ''
		input.focus()
		return new Promise((resolve) => {
			const done = (value) => {
				box.hidden = true
				input.value = '' // never kept
				confirm.removeEventListener('click', onConfirm)
				cancel.removeEventListener('click', onCancel)
				input.removeEventListener('keydown', onKey)
				resolve(value)
			}
			const confirm = view.el('password-confirm')
			const cancel = view.el('password-cancel')
			const onConfirm = () => {
				if (input.value !== '') {
					done(input.value)
				}
			}
			const onCancel = () => done(null)
			const onKey = (e) => {
				if (e.key === 'Enter') {
					e.preventDefault()
					onConfirm()
				} else if (e.key === 'Escape') {
					e.preventDefault()
					onCancel()
				}
			}
			confirm.addEventListener('click', onConfirm)
			cancel.addEventListener('click', onCancel)
			input.addEventListener('keydown', onKey)
		})
	}

	function start() {
		const box = document.getElementById('medientagger-settings')
		if (!box) {
			return
		}
		let settings = null
		let devices = []
		try {
			devices = JSON.parse(box.dataset.devices || '[]')
		} catch (e) {
			devices = []
		}
		const view = {
			el: (id) => document.getElementById('medientagger-' + id),
			text: (key) => box.dataset[key] || '',
			url: (key) => box.dataset['url' + key.charAt(0).toUpperCase() + key.slice(1)] || '',
			showDevices: (list, newIds) => renderDevices(list, newIds, view, () => settings),
			devices,
		}
		settings = createSettings(view, {
			request,
			confirm: (text) => root.confirm(text),
			askPassword: (area, error) => askPassword(view, area, error),
			checkPassword: (password) => checkPassword(view.url('confirm'), password),
			copy: (text) => navigator.clipboard.writeText(text),
		})
		view.el('create').addEventListener('click', () => settings.createToken())
		view.el('remove-ai').addEventListener('click', () => settings.removeAiData())
		view.el('copy').addEventListener('click', () => settings.copyToken())
		view.el('token-value').addEventListener('focus', (e) => e.target.select())
	}

	if (document.readyState === 'loading') {
		document.addEventListener('DOMContentLoaded', start)
	} else {
		start()
	}
})(typeof window !== 'undefined' ? window : globalThis)
