<?php
/**
 * Personal settings form of Media Tagger. Every text is translated here and escaped with p();
 * js/personal.js only shows texts it gets from these attributes or from the server's JSON answers (textContent).
 * The list of PCs comes as JSON in data-devices (names and times only). This page never contains a token or its hash.
 *
 * @var \OCP\IL10N $l
 * @var array{status: ?array{hasToken: bool, tokenStatus: string, devices: list<array{id: int, name: string, named: bool, details: string, ai: string}>, hasAiData: bool, aiDataStatus: string}, urls: array{token: string, aiData: string, windowsApp: string}} $_
 */
$status = $_['status'];
if ($status === null) {
	return;
}
?>
<div id="medientagger-settings" class="section"
	data-url-token="<?php p($_['urls']['token']); ?>"
	data-url-ai-data="<?php p($_['urls']['aiData']); ?>"
	data-devices="<?php p((string)json_encode($status['devices'])); ?>"
	data-confirm-revoke="<?php p($l->t('Revoke the token of “%s”? The desktop app on that PC can then no longer upload anything until it gets a new token.', ['{name}'])); ?>"
	data-confirm-remove="<?php p($l->t('Remove all AI tags, descriptions and image texts from the server? This cannot be undone.')); ?>"
	data-rename="<?php p($l->t('Rename')); ?>"
	data-revoke="<?php p($l->t('Revoke')); ?>"
	data-save="<?php p($l->t('Save')); ?>"
	data-cancel="<?php p($l->t('Cancel')); ?>"
	data-name-label="<?php p($l->t('Name of the PC')); ?>"
	data-msg-name-invalid="<?php p($l->t('The name needs 1 to %s characters.', ['64'])); ?>"
	data-msg-password-needed="<?php p($l->t('Please confirm your password and try again.')); ?>"
	data-msg-rate="<?php p($l->t('Too many attempts – please wait a few minutes.')); ?>"
	data-msg-failed="<?php p($l->t('Something went wrong – please reload the page and try again.')); ?>"
	data-msg-copy-failed="<?php p($l->t('The token could not be copied – select it and copy it by hand.')); ?>"
	data-msg-revoked="<?php p($l->t('The token was revoked.')); ?>">
	<h2><?php p($l->t('Media Tagger')); ?></h2>
	<p class="settings-hint"><?php p($l->t('Media Tagger lets the Nextcloud search find your photos, videos and memes by what they show. The Media Tagger app for Windows on your PC stores the tags, descriptions and image texts for this here; only you can see them.')); ?></p>
	<p class="settings-hint"><?php p($l->t('It needs a PC with a graphics card with at least 16 GB of video memory.')); ?>
		<a href="<?php p($_['urls']['windowsApp']); ?>" target="_blank" rel="noreferrer noopener"><?php p($l->t('Get the Windows app')); ?></a></p>

	<h3><?php p($l->t('Tokens for the desktop app')); ?></h3>
	<p><?php p($l->t('The desktop app signs in with a token; every PC gets one of its own. With it, the app can only find your files by path and read and change your private tags, descriptions and image texts – it cannot open, change or delete files.')); ?></p>
	<p><?php p($l->t('The desktop app sets the name of the PC when you save the token there; you can change it here.')); ?></p>
	<p id="medientagger-token-status"><?php p($status['tokenStatus']); ?></p>
	<ul id="medientagger-devices" class="medientagger-devices"></ul>
	<div id="medientagger-new-token" class="medientagger-new-token" hidden>
		<p class="medientagger-warning"><?php p($l->t('Copy the token now and paste it into the desktop app (Setup → Token). It is shown only this once – after leaving this page nobody can display it again.')); ?></p>
		<input id="medientagger-token-value" type="text" readonly autocomplete="off" spellcheck="false"
			aria-label="<?php p($l->t('New token')); ?>">
		<button id="medientagger-copy" type="button"><?php p($l->t('Copy')); ?></button>
		<span id="medientagger-copied" hidden><?php p($l->t('Copied.')); ?></span>
	</div>
	<p class="medientagger-buttons">
		<button id="medientagger-create" type="button" class="primary"><?php p($l->t('Create token')); ?></button>
	</p>

	<h3><?php p($l->t('AI data')); ?></h3>
	<p><?php p($l->t('Removes all AI tags, descriptions and image texts stored for you; your own tags and descriptions stay. The desktop app does not upload the removed AI tags again, but it does upload new or changed descriptions and image texts from later analyses; they can be switched off there under Setup → Analysis.')); ?></p>
	<p id="medientagger-ai-status"><?php p($status['aiDataStatus']); ?></p>
	<p class="medientagger-buttons">
		<button id="medientagger-remove-ai" type="button"<?php if (!$status['hasAiData']): ?> hidden<?php endif; ?>><?php p($l->t('Remove all AI data')); ?></button>
	</p>

	<p id="medientagger-message" role="status" aria-live="polite"></p>
</div>
