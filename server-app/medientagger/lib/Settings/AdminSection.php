<?php

declare(strict_types=1);

namespace OCA\Medientagger\Settings;

use OCA\Medientagger\AppInfo\Application;
use OCP\IL10N;
use OCP\IURLGenerator;
use OCP\Settings\IIconSection;

/** Own section "Media Tagger" in the administration settings (only administrators see it). */
final class AdminSection implements IIconSection {
	public function __construct(
		private IL10N $l10n,
		private IURLGenerator $urlGenerator,
	) {
	}

	#[\Override]
	public function getID(): string {
		return Application::APP_ID;
	}

	#[\Override]
	public function getName(): string {
		return $this->l10n->t('Media Tagger');
	}

	#[\Override]
	public function getPriority(): int {
		return 90;
	}

	#[\Override]
	public function getIcon(): string {
		return $this->urlGenerator->imagePath(Application::APP_ID, 'app-dark.svg');
	}
}
