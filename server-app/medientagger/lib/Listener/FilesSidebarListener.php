<?php

declare(strict_types=1);

namespace OCA\Medientagger\Listener;

use OCA\Medientagger\AppInfo\Application;
use OCA\Medientagger\Db\TokenMapper;
use OCP\AppFramework\Http\Events\BeforeTemplateRenderedEvent;
use OCP\AppFramework\Services\IInitialState;
use OCP\EventDispatcher\Event;
use OCP\EventDispatcher\IEventListener;
use OCP\IL10N;
use OCP\IURLGenerator;
use OCP\IUserSession;
use OCP\Util;

/**
 * Puts the "Media Tagger" tab into the Files sidebar: on the Files app's page (signed in) it adds
 * js/sidebar.js + css/sidebar.css and hands the script its translated texts and the OCS addresses as initial state
 * ("medientagger" / "sidebar"). The script translates nothing itself and gets no other data from the page. Whether the
 * user has a token yet (hasToken): without one, an empty tab names the Windows app that brings the tags and links the
 * personal settings, where the token is created.
 *
 * @template-implements IEventListener<Event>
 * @psalm-suppress ClassMustBeFinal Not final: the unit test replaces addAssets() (Util needs a running Nextcloud).
 */
class FilesSidebarListener implements IEventListener {
	public const string STATE_KEY = 'sidebar';

	public function __construct(
		private IInitialState $initialState,
		private IURLGenerator $urlGenerator,
		private IL10N $l10n,
		private IUserSession $userSession,
		private TokenMapper $tokens,
	) {
	}

	#[\Override]
	public function handle(Event $event): void {
		if (!$event instanceof BeforeTemplateRenderedEvent || !$event->isLoggedIn() || $event->getResponse()->getApp() !== 'files') {
			return;
		}
		$this->initialState->provideInitialState(self::STATE_KEY, $this->state());
		$this->addAssets();
	}

	/** @return array{urls: array<string, string>, texts: array<string, string>, hasToken: bool} */
	public function state(): array {
		$url = fn (string $route): string => $this->urlGenerator->linkToOCSRouteAbsolute(Application::APP_ID . '.sidebar.' . $route, ['format' => 'json']);
		$uid = $this->userSession->getUser()?->getUID();
		return [
			'hasToken' => $uid !== null && $this->tokens->findForUser($uid) !== [],
			'urls' => ['file' => $url('file'), 'add' => $url('addTag'), 'remove' => $url('removeTag'),
				'windowsApp' => Application::windowsAppPage($this->l10n->getLanguageCode()),
				// the personal settings, where a token for the Windows app is created
				'settings' => $this->urlGenerator->linkToRouteAbsolute('settings.PersonalSettings.index', ['section' => Application::APP_ID])],
			'texts' => [
				'tabName' => $this->l10n->t('Media Tagger'),
				'privacyHint' => $this->l10n->t('Only you can see what this tab shows.'),
				'loading' => $this->l10n->t('Loading …'),
				'noTags' => $this->l10n->t('No tags yet.'),
				'sourceAi' => $this->l10n->t('Tag from the AI'),
				'sourceManual' => $this->l10n->t('Your tag'),
				'aiMark' => $this->l10n->t('AI'),
				'remove' => $this->l10n->t('Remove tag {tag}'),
				'removeHint' => $this->l10n->t('Media Tagger does not add back AI tags that you remove here.'),
				'removedTag' => $this->l10n->t('“{tag}” removed.'),
				'addBack' => $this->l10n->t('Add back as own tag'),
				'addLabel' => $this->l10n->t('New tag'),
				'addButton' => $this->l10n->t('Add'),
				'descriptionTitle' => $this->l10n->t('Description'),
				'textTitle' => $this->l10n->t('Text in the image'),
				'invalidTag' => $this->l10n->t('Allowed: letters, digits, spaces and hyphens; a letter or digit at the start and end; at most 64 characters.'),
				'invalidChar' => $this->l10n->t('“{char}” is not allowed in tags.'),
				'notAvailable' => $this->l10n->t('This file is no longer in your files (deleted or no longer shared). Reload the page.'),
				'rate' => $this->l10n->t('Too many attempts – please wait a few minutes.'),
				'failed' => $this->l10n->t('Something went wrong – please reload the page and try again.'),
				'appHint' => $this->l10n->t('Tags, descriptions and texts from images come from the Windows app on your PC. No PC is connected to your account yet.'),
				'appLink' => $this->l10n->t('Download the Windows app'),
				'settingsLink' => $this->l10n->t('Create token'),
			],
		];
	}

	/** js/sidebar.js and css/sidebar.css on the Files app's page. */
	protected function addAssets(): void {
		Util::addScript(Application::APP_ID, 'sidebar');
		Util::addStyle(Application::APP_ID, 'sidebar');
	}
}
