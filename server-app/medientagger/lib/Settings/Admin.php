<?php

declare(strict_types=1);

namespace OCA\Medientagger\Settings;

use OCA\Medientagger\AppInfo\Application;
use OCP\AppFramework\Http\TemplateResponse;
use OCP\IL10N;
use OCP\IURLGenerator;
use OCP\Settings\ISettings;
use OCP\Util;

/**
 * The form in the administration section: what each user needs, the occ commands of the app, what removing the app
 * leaves behind, and the admin documentation. Only text (translated in the template); it reads no user data.
 *
 * @psalm-suppress ClassMustBeFinal Not final: the unit test replaces addAssets() (Util needs a running Nextcloud).
 */
class Admin implements ISettings {
	public function __construct(
		private IURLGenerator $urlGenerator,
		private IL10N $l10n,
	) {
	}

	#[\Override]
	public function getForm(): TemplateResponse {
		$this->addAssets();
		return new TemplateResponse(Application::APP_ID, 'admin', [
			'urls' => [
				'windowsApp' => Application::windowsAppPage($this->l10n->getLanguageCode()),
				'personal' => $this->urlGenerator->linkToRouteAbsolute('settings.PersonalSettings.index', ['section' => Application::APP_ID]),
				'documentation' => Application::ADMIN_DOCUMENTATION,
			],
		], TemplateResponse::RENDER_AS_BLANK);
	}

	/** css/admin.css on the settings page. */
	protected function addAssets(): void {
		Util::addStyle(Application::APP_ID, 'admin');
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
