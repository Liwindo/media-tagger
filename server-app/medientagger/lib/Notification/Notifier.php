<?php

declare(strict_types=1);

namespace OCA\Medientagger\Notification;

use OCA\Medientagger\AppInfo\Application;
use OCP\IURLGenerator;
use OCP\L10N\IFactory;
use OCP\Notification\IAction;
use OCP\Notification\INotification;
use OCP\Notification\INotifier;
use OCP\Notification\UnknownNotificationException;

/**
 * Turns the notice that the install step stores for each admin into text in the admin's language: this server app
 * analyses nothing itself, the tags come from the Windows app on the PC of each user. Links to the project page and to
 * the personal settings (where a token for the Windows app is created).
 */
final class Notifier implements INotifier {
	public const string SUBJECT = 'windows_app';

	public function __construct(
		private IFactory $l10nFactory,
		private IURLGenerator $urlGenerator,
	) {
	}

	#[\Override]
	public function getID(): string {
		return Application::APP_ID;
	}

	#[\Override]
	public function getName(): string {
		return $this->l10nFactory->get(Application::APP_ID)->t('Media Tagger');
	}

	#[\Override]
	public function prepare(INotification $notification, string $languageCode): INotification {
		if ($notification->getApp() !== Application::APP_ID || $notification->getSubject() !== self::SUBJECT) {
			throw new UnknownNotificationException();
		}
		$l = $this->l10nFactory->get(Application::APP_ID, $languageCode);
		$page = Application::windowsAppPage($languageCode);
		$settings = $this->urlGenerator->linkToRouteAbsolute('settings.PersonalSettings.index', ['section' => Application::APP_ID]);

		$notification
			->setParsedSubject($l->t('Media Tagger is installed – the tags come from the Windows app'))
			->setParsedMessage($l->t('This server app does not analyse any files itself. Each user needs the Windows app on a PC whose graphics card has at least 16 GB of video memory, and a token from the personal settings. The Windows app analyses photos, videos and memes there with local AI and stores tags, descriptions and texts from images here; only that user can see them.'))
			->setLink($page)
			->setIcon($this->urlGenerator->getAbsoluteURL($this->urlGenerator->imagePath(Application::APP_ID, 'app-dark.svg')));

		$download = $notification->createAction();
		$download->setParsedLabel($l->t('Download the Windows app'))->setLink($page, IAction::TYPE_WEB)->setPrimary(true);
		$notification->addParsedAction($download);
		$token = $notification->createAction();
		$token->setParsedLabel($l->t('Open the personal settings'))->setLink($settings, IAction::TYPE_WEB);
		$notification->addParsedAction($token);
		return $notification;
	}
}
