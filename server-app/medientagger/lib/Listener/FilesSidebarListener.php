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
 * user has a token yet (hasToken): without one, an empty tab names the Windows app that brings the tags.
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
				'windowsApp' => Application::windowsAppPage($this->l10n->getLanguageCode())],
			'texts' => [
				'tabName' => $this->l10n->t('Media Tagger'),
				'loading' => $this->l10n->t('Loading …'),
				'noTags' => $this->l10n->t('No tags yet.'),
				'sourceAi' => $this->l10n->t('Tag from the AI'),
				'sourceManual' => $this->l10n->t('Your tag'),
				'aiMark' => $this->l10n->t('AI'),
				'remove' => $this->l10n->t('Remove tag {tag}'),
				'removeHint' => $this->l10n->t('Media Tagger does not add back AI tags that you remove here.'),
				'addLabel' => $this->l10n->t('New tag'),
				'addButton' => $this->l10n->t('Add'),
				'descriptionTitle' => $this->l10n->t('Description'),
				'textTitle' => $this->l10n->t('Text read in the image'),
				'invalidTag' => $this->l10n->t('Tags may contain letters, digits, spaces and hyphens (at most 64 characters).'),
				'notAvailable' => $this->l10n->t('This file is not available.'),
				'rate' => $this->l10n->t('Too many attempts – please wait a few minutes.'),
				'failed' => $this->l10n->t('Something went wrong – please reload the page and try again.'),
				'appHint' => $this->l10n->t('Tags, descriptions and image texts come from the Media Tagger app for Windows on your PC. No PC is connected to your account yet.'),
				'appLink' => $this->l10n->t('Get the Windows app'),
			],
		];
	}

	/** js/sidebar.js and css/sidebar.css on the Files app's page. */
	protected function addAssets(): void {
		Util::addScript(Application::APP_ID, 'sidebar');
		Util::addStyle(Application::APP_ID, 'sidebar');
	}
}
