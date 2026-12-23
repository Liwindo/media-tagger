/**
 * Media Tagger - personal settings. Plain JavaScript, no build step, no packages.
 *
 * Every text comes translated from the server (data attributes of #medientagger-settings, or the JSON answers) and is
 * shown with textContent only - nothing is ever parsed as HTML.
 *
 * SECURITY: a token appears only in the answer to "Create token" and is only put into
 * the token field. It is not stored anywhere (no storage, no cookie, no URL) and the field is cleared when a token is
 * revoked; after leaving the page nothing can show it again. The list of PCs holds only names and times.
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

	/**
	 * @param {object} view
	 *   view.el(id)  -> element with textContent, hidden, value, disabled (ids without the "medientagger-" prefix)
	 *   view.text(key) -> translated text from the data attributes (confirmRevoke, msgFailed, ...)
	 *   view.url(key)  -> "token" | "aiData"
	 *   view.showDevices(devices) -> shows the list of PCs (id, name, named, details, ai)
	 *   view.devices -> the initial list (from the page)
	 * @param {object} deps
	 *   deps.request(method, url, body) -> Promise<{status: number, data: any}>
	 *   deps.confirm(text) -> boolean
	 *   deps.withPassword(action, onCancel) -> runs action after Nextcloud's password confirmation (if needed)
	 *   deps.copy(text) -> Promise
	 */
	function createSettings(view, deps) {
		const state = { devices: [], busy: false }

		function message(text) {
			view.el('message').textContent = text || ''
		}

		function failure(status) {
			if (status === 403) {
				return view.text('msgPasswordNeeded') // password confirmation missing or too old
			}
			if (status === 429) {
				return view.text('msgRate')
			}
			return view.text('msgFailed') // incl. 412 (request token expired: reload)
		}

		function showDevices(list) {
			state.devices = (Array.isArray(list) ? list : []).map(device).filter((d) => d !== null)
			view.showDevices(state.devices)
		}

		function applyStatus(s) {
			if (!s || typeof s !== 'object') {
				return
			}
			view.el('token-status').textContent = String(s.tokenStatus || '')
			showDevices(s.devices)
			view.el('ai-status').textContent = String(s.aiDataStatus || '')
			view.el('remove-ai').hidden = s.hasAiData !== true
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

		/** One request; answers the JSON data, or null after showing what went wrong (the server's text if it sent one). */
		async function send(method, url, body) {
			setBusy(true)
			try {
				const r = await deps.request(method, url, body)
				const data = r.data && typeof r.data === 'object' ? r.data : null
				if (r.status !== 200 || data === null) {
					if (data !== null) {
						applyStatus(data.status)
					}
					message(data !== null && typeof data.message === 'string' && data.message !== '' ? data.message : failure(r.status))
					return null
				}
				return data
			} catch (e) {
				message(view.text('msgFailed'))
				return null
			} finally {
				setBusy(false)
			}
		}

		function find(id) {
			return state.devices.find((d) => d.id === id) || null
		}

		/** A token for another PC: the other tokens stay valid, so nothing to confirm. */
		function createToken() {
			if (state.busy) {
				return Promise.resolve()
			}
			message('')
			hideToken()
			return new Promise((resolve) => {
				deps.withPassword(async () => {
					const data = await send('POST', view.url('token'))
					if (data !== null) {
						if (typeof data.token === 'string' && TOKEN_FORMAT.test(data.token)) {
							view.el('token-value').value = data.token
							view.el('new-token').hidden = false
						} else {
							message(view.text('msgFailed'))
						}
						applyStatus(data.status)
					}
					resolve()
				}, resolve)
			})
		}

		async function revokeToken(id) {
			const d = find(id)
			if (state.busy || d === null || !deps.confirm(view.text('confirmRevoke').replace('{name}', () => d.name))) {
				return
			}
			message('')
			const data = await send('DELETE', tokenUrl(view.url('token'), d.id))
			if (data !== null) {
				hideToken()
				applyStatus(data.status)
				message(view.text('msgRevoked'))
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
				message(view.text('msgNameInvalid'))
				return false
			}
			message('')
			const data = await send('PUT', tokenUrl(view.url('token'), d.id), { name: clean })
			if (data === null) {
				return false
			}
			applyStatus(data.status)
			return true
		}

		function removeAiData() {
			if (state.busy || !deps.confirm(view.text('confirmRemove'))) {
				return Promise.resolve()
			}
			message('')
			return new Promise((resolve) => {
				deps.withPassword(async () => {
					const data = await send('POST', view.url('aiData'))
					if (data !== null) {
						applyStatus(data.status)
						message(String(data.message || ''))
					}
					resolve()
				}, resolve)
			})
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
				message(view.text('msgCopyFailed'))
			}
		}

		showDevices(view.devices)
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

	/** OCS request with the session: answers {status, data} with the data inside Nextcloud's OCS envelope. */
	async function request(method, url, body) {
		const response = await fetch(url, {
			method,
			credentials: 'same-origin',
			cache: 'no-store',
			headers: { requesttoken: requestToken(), 'OCS-APIRequest': 'true', Accept: 'application/json', 'Content-Type': 'application/json' },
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

	/** Nextcloud's password confirmation (shown only when the last confirmation is older than 30 minutes). */
	function withPassword(action, onCancel) {
		const pc = root.OC && root.OC.PasswordConfirmation
		if (pc && typeof pc.requirePasswordConfirmation === 'function') {
			pc.requirePasswordConfirmation(action, {}, onCancel)
		} else {
			action() // the server still checks it (#[PasswordConfirmationRequired]) and answers 403 if needed
		}
	}

	function button(text, onClick) {
		const b = document.createElement('button')
		b.type = 'button'
		b.textContent = text
		b.addEventListener('click', onClick)
		return b
	}

	function span(className, text) {
		const s = document.createElement('span')
		s.className = className
		s.textContent = text
		return s
	}

	/** The list of PCs: name, times, "Rename" (edits in the row) and "Revoke". */
	function renderDevices(list, view, settings) {
		const ul = view.el('devices')
		ul.replaceChildren()
		for (const d of list) {
			const li = document.createElement('li')
			li.className = 'medientagger-device'
			const show = () => {
				const name = span('medientagger-device-name' + (d.named ? '' : ' medientagger-unnamed'), d.name)
				const details = span('medientagger-device-details', d.ai ? d.details + ' ' + d.ai : d.details)
				const rename = button(view.text('rename'), edit)
				const revoke = button(view.text('revoke'), () => settings().revokeToken(d.id))
				li.replaceChildren(name, details, rename, revoke)
			}
			const edit = () => {
				const input = document.createElement('input')
				input.type = 'text'
				input.maxLength = MAX_NAME
				input.value = d.named ? d.name : ''
				input.setAttribute('aria-label', view.text('nameLabel'))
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
				li.replaceChildren(input, button(view.text('save'), save), button(view.text('cancel'), show))
				input.focus()
			}
			show()
			ul.appendChild(li)
		}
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
			showDevices: (list) => renderDevices(list, view, () => settings),
			devices,
		}
		settings = createSettings(view, {
			request,
			confirm: (text) => root.confirm(text),
			withPassword,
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
