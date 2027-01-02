<?php
/**
 * Administration settings of Media Tagger: what each user needs, the occ commands of the app, what removing the app
 * leaves behind, and the admin documentation. Only text, no action and no user data; every text is translated here and
 * escaped with p(). Commands and arguments stay untranslated (they are typed as they are).
 *
 * @var \OCP\IL10N $l
 * @var array{urls: array{windowsApp: string, personal: string, documentation: string}} $_
 */
$commands = [
	['medientagger:token <user> --list', $l->t('Lists the tokens of a user: name of the PC and times, never a token itself.')],
	['medientagger:token <user> --create', $l->t('Creates another token for the user and shows it once.')],
	['medientagger:token <user> --revoke=<id>', $l->t('Revokes one token (id from --list); --revoke-all revokes all tokens of the user.')],
	['medientagger:purge --orphans', $l->t('Deletes the data of deleted files; also runs every day by itself.')],
	['medientagger:purge --user=<user> --force', $l->t('Deletes the tags, descriptions, texts from images and tokens of one user.')],
	['medientagger:purge --all --force', $l->t('Deletes the tags, descriptions, texts from images and tokens of all users.')],
	['medientagger:tag <user> <path> <tag> …', $l->t('For tests: adds own tags to a file; --remove removes them, --list lists them.')],
];
?>
<div id="medientagger-admin" class="section">
	<h2><?php p($l->t('Media Tagger')); ?></h2>
	<p class="settings-hint"><?php p($l->t('Media Tagger lets the Nextcloud search find photos, videos and memes by what they show.')); ?></p>
	<p class="settings-hint"><?php p($l->t('This server app stores the tags, descriptions and texts from images of each user and adds them to the search; it analyses no files itself.')); ?></p>

	<h3><?php p($l->t('What users need')); ?></h3>
	<ul class="medientagger-list">
		<li><?php p($l->t('The Windows app on a PC whose graphics card has at least 16 GB of video memory.')); ?>
			<a href="<?php p($_['urls']['windowsApp']); ?>" target="_blank" rel="noreferrer noopener"><?php p($l->t('Download the Windows app')); ?></a></li>
		<li><?php p($l->t('A token from their personal settings, one for each PC.')); ?>
			<a href="<?php p($_['urls']['personal']); ?>"><?php p($l->t('Open the personal settings')); ?></a></li>
	</ul>

	<h3><?php p($l->t('Commands for occ')); ?></h3>
	<p><?php p($l->t('Run them as the web server user in the Nextcloud folder, for example:')); ?>
		<code>sudo -u &lt;webuser&gt; php occ list medientagger</code></p>
	<table class="medientagger-commands">
		<?php foreach ($commands as [$command, $what]): ?>
		<tr><td><code><?php p($command); ?></code></td><td><?php p($what); ?></td></tr>
		<?php endforeach; ?>
	</table>
	<p><?php p($l->t('Rejected tokens count as failed logins in the brute-force protection of Nextcloud. This lifts a throttle at once:')); ?>
		<code>occ security:bruteforce:reset &lt;ip&gt;</code></p>

	<h3><?php p($l->t('Removing the app')); ?></h3>
	<p><?php p($l->t('Disabling or removing the app deletes no data. To delete the tags, descriptions, texts from images and tokens of all users, run first:')); ?>
		<code>occ medientagger:purge --all --force</code></p>

	<p><a class="medientagger-link" href="<?php p($_['urls']['documentation']); ?>" target="_blank" rel="noreferrer noopener"><?php p($l->t('Admin documentation')); ?></a></p>
</div>
