<?php

declare(strict_types=1);

namespace OCA\Medientagger\Settings;

use OCA\Medientagger\AppInfo\Application;
use OCA\Medientagger\Service\AccountService;
use OCP\AppFramework\Http\TemplateResponse;
use OCP\IL10N;
use OCP\IURLGenerator;
use OCP\IUserSession;
use OCP\Settings\ISettings;
use OCP\Util;

/**
 * The form in the personal section: token status + create/revoke, AI data + remove. All texts are rendered
 * here (server-side translations); js/personal.js only shows them. The page never contains the token or its hash.
 *
 * @psalm-suppress ClassMustBeFinal Not final: the unit test replaces addAssets() (Util needs a running Nextcloud).
 */
class Personal implements ISettings {
	public function __construct(
		private AccountService $account,
		private IUserSession $userSession,
		private IURLGenerator $urlGenerator,
		private IL10N $l10n,
	) {
	}

	#[\Override]
	public function getForm(): TemplateResponse {
		$uid = $this->userSession->getUser()?->getUID();
		$this->addAssets();
		return new TemplateResponse(Application::APP_ID, 'personal', [
			'status' => $uid === null ? null : $this->account->status($uid),
			'urls' => [
				// OCS routes; "format" ends up in the query: the answers are JSON
				'token' => $this->urlGenerator->linkToOCSRouteAbsolute(Application::APP_ID . '.settings.createToken', ['format' => 'json']),
				'aiData' => $this->urlGenerator->linkToOCSRouteAbsolute(Application::APP_ID . '.settings.removeAiData', ['format' => 'json']),
				// Nextcloud's own password confirmation: the page asks for the password when a route above needs it
				'confirm' => $this->urlGenerator->linkToRoute('core.login.confirmPassword'),
				'windowsApp' => Application::windowsAppPage($this->l10n->getLanguageCode()),
			],
		], TemplateResponse::RENDER_AS_BLANK);
	}

	/** js/personal.js and css/personal.css on the settings page. */
	protected function addAssets(): void {
		Util::addScript(Application::APP_ID, 'personal');
		Util::addStyle(Application::APP_ID, 'personal');
	}

	#[\Override]
	public function getSection(): string {
		return Application::APP_ID;
	}

	#[\Override]
	public function getPriority(): int {
		return 10;
	}
}
