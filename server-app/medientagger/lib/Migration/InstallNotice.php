<?php

declare(strict_types=1);

namespace OCA\Medientagger\Migration;

use OCA\Medientagger\AppInfo\Application;
use OCA\Medientagger\Notification\Notifier;
use OCP\AppFramework\Utility\ITimeFactory;
use OCP\IAppConfig;
use OCP\IGroupManager;
use OCP\Migration\IOutput;
use OCP\Migration\IRepairStep;
use OCP\Notification\IManager;

/**
 * Install step: one notification for every active admin that each user needs the Windows app (text: Notifier).
 * Nextcloud also runs install steps when an installed app is enabled again, so an app value keeps it to one notice.
 * A notification that fails is only a warning - it must never stop the installation.
 */
final class InstallNotice implements IRepairStep {
	private const string SENT = 'install_notice_sent';

	public function __construct(
		private IAppConfig $appConfig,
		private IGroupManager $groupManager,
		private IManager $notifications,
		private ITimeFactory $time,
	) {
	}

	#[\Override]
	public function getName(): string {
		return 'Tell the admins that each user needs the Media Tagger app for Windows';
	}

	#[\Override]
	public function run(IOutput $output): void {
		if ($this->appConfig->getValueBool(Application::APP_ID, self::SENT)) {
			return;
		}
		$admins = $this->groupManager->get('admin')?->getUsers() ?? [];
		foreach ($admins as $admin) {
			if (!$admin->isEnabled()) {
				continue;
			}
			try {
				$notification = $this->notifications->createNotification();
				$notification->setApp(Application::APP_ID)
					->setUser($admin->getUID())
					->setDateTime($this->time->getDateTime())
					->setObject('app', Application::APP_ID)
					->setSubject(Notifier::SUBJECT);
				$this->notifications->notify($notification);
			} catch (\Exception $e) {
				$output->warning('Notice for ' . $admin->getUID() . ' not sent: ' . $e->getMessage());
			}
		}
		$this->appConfig->setValueBool(Application::APP_ID, self::SENT, true);
	}
}
