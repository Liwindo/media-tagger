<?php
/**
 * Personal settings form of Media Tagger. Every text is translated here and escaped with p();
 * js/personal.js only shows texts it gets from these attributes or from the server's JSON answers (textContent).
 * The list of PCs comes as JSON in data-devices (names and times only). This page never contains a token or its hash.
 * The password field is used only when Nextcloud asks for the password before a change; the script sends it to
 * Nextcloud's own confirmation route (data-url-confirm) and clears the field.
 *
 * @var \OCP\IL10N $l
 * @var array{status: ?array{hasToken: bool, tokenStatus: string, devices: list<array{id: int, name: string, named: bool, details: string, ai: string}>, hasAiData: bool, aiDataStatus: string}, urls: array{token: string, aiData: string, confirm: string, windowsApp: string}} $_
 */
$status = $_['status'];
if ($status === null) {
	return;
}
?>
<div id="medientagger-settings" class="section"
	data-url-token="<?php p($_['urls']['token']); ?>"
	data-url-ai-data="<?php p($_['urls']['aiData']); ?>"
	data-url-confirm="<?php p($_['urls']['confirm']); ?>"
	data-devices="<?php p((string)json_encode($status['devices'])); ?>"
	data-confirm-revoke="<?php p($l->t('Revoke the token of “%s”? The Windows app on that PC can then no longer upload anything until it gets a new token. What it has uploaded so far stays.', ['{name}'])); ?>"
	data-confirm-remove="<?php p($l->t('Remove all AI tags, descriptions and texts from images on the server? Your own tags and descriptions stay. This cannot be undone.')); ?>"
	data-rename="<?php p($l->t('Rename')); ?>"
	data-revoke="<?php p($l->t('Revoke')); ?>"
	data-save="<?php p($l->t('Save')); ?>"
	data-cancel="<?php p($l->t('Cancel')); ?>"
	data-name-label="<?php p($l->t('Name of the PC')); ?>"
	data-new-label="<?php p($l->t('New')); ?>"
	data-msg-name-invalid="<?php p($l->t('The name must be 1 to %s characters long.', ['64'])); ?>"
	data-msg-password-wrong="<?php p($l->t('The password is not correct.')); ?>"
	data-msg-rate="<?php p($l->t('Too many attempts – please wait a few minutes.')); ?>"
	data-msg-failed="<?php p($l->t('Something went wrong – please reload the page and try again.')); ?>"
	data-msg-copy-failed="<?php p($l->t('The token could not be copied – select it and copy it by hand.')); ?>"
	data-msg-revoked="<?php p($l->t('The token was revoked.')); ?>">
	<h2><?php p($l->t('Media Tagger')); ?></h2>
	<p class="settings-hint"><?php p($l->t('Media Tagger lets the Nextcloud search find your photos, videos and memes by what they show.')); ?></p>
	<p class="settings-hint"><?php p($l->t('The Windows app analyses them on your PC with local AI and stores tags, descriptions and texts from images here; only you can see them.')); ?></p>
	<p class="settings-hint"><?php p($l->t('The Windows app needs a PC whose graphics card has at least 16 GB of video memory.')); ?>
		<a href="<?php p($_['urls']['windowsApp']); ?>" target="_blank" rel="noreferrer noopener"><?php p($l->t('Download the Windows app')); ?></a></p>

	<h3><?php p($l->t('Tokens for the Windows app')); ?></h3>
	<p><?php p($l->t('The Windows app signs in to your account with a token; every PC gets its own.')); ?></p>
	<p><?php p($l->t('With it, the app can find your files by path and read and change your private tags, descriptions and texts from images – it cannot open, change or delete files.')); ?></p>
	<ol class="medientagger-steps">
		<li><?php p($l->t('Install the Windows app on the PC.')); ?></li>
		<li><?php p($l->t('Create a token here. It is shown only once.')); ?></li>
		<li><?php p($l->t('Paste it into the Windows app under Settings → Nextcloud → Token. The PC then appears here with its name.')); ?></li>
	</ol>
	<p id="medientagger-token-status"><?php p($status['tokenStatus']); ?></p>
	<ul id="medientagger-devices" class="medientagger-devices"></ul>
	<div id="medientagger-new-token" class="medientagger-new-token" hidden>
		<p class="medientagger-warning"><?php p($l->t('Copy the token and paste it into the Windows app. It is shown only this once – after you leave this page, nobody can show it again.')); ?></p>
		<input id="medientagger-token-value" type="text" readonly autocomplete="off" spellcheck="false"
			aria-label="<?php p($l->t('New token')); ?>">
		<button id="medientagger-copy" type="button"><?php p($l->t('Copy')); ?></button>
		<span id="medientagger-copied" hidden><?php p($l->t('Copied.')); ?></span>
		<p class="medientagger-hint"><?php p($l->t('Token lost? Create a new one and revoke the old one in the list.')); ?></p>
	</div>
	<p id="medientagger-token-buttons" class="medientagger-buttons">
		<button id="medientagger-create" type="button" class="primary"><?php p($l->t('Create token')); ?></button>
	</p>
	<p id="medientagger-token-message" class="medientagger-message" role="status" aria-live="polite"></p>

	<h3><?php p($l->t('AI data')); ?></h3>
	<div id="medientagger-ai-explain"<?php if (!$status['hasAiData']): ?> hidden<?php endif; ?>>
		<p><?php p($l->t('Removes all AI tags, descriptions and texts from images stored for you. Your own tags and descriptions stay.')); ?></p>
		<p><?php p($l->t('The Windows app does not upload the removed AI tags again, but it does upload descriptions and texts from images of later analyses.')); ?></p>
		<p><?php p($l->t('Settings → Analysis in the Windows app switches them off.')); ?></p>
	</div>
	<p id="medientagger-ai-status"><?php p($status['aiDataStatus']); ?></p>
	<p id="medientagger-ai-buttons" class="medientagger-buttons">
		<button id="medientagger-remove-ai" type="button" class="medientagger-danger"<?php if (!$status['hasAiData']): ?> hidden<?php endif; ?>><?php p($l->t('Remove all AI data')); ?></button>
	</p>
	<p id="medientagger-ai-message" class="medientagger-message" role="status" aria-live="polite"></p>

	<div id="medientagger-password" class="medientagger-password" hidden>
		<label for="medientagger-password-value"><?php p($l->t('Your Nextcloud password')); ?></label>
		<p class="medientagger-hint"><?php p($l->t('Nextcloud asks for your password before this change.')); ?></p>
		<input id="medientagger-password-value" type="password" autocomplete="current-password">
		<button id="medientagger-password-confirm" type="button" class="primary"><?php p($l->t('Confirm')); ?></button>
		<button id="medientagger-password-cancel" type="button"><?php p($l->t('Cancel')); ?></button>
		<p id="medientagger-password-error" class="medientagger-message medientagger-error" role="alert"></p>
	</div>
</div>
