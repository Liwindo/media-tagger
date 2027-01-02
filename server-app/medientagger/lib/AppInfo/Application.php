<?php

declare(strict_types=1);

namespace OCA\Medientagger\AppInfo;

use OCA\Medientagger\Listener\FilesSidebarListener;
use OCA\Medientagger\Listener\UserDeletedListener;
use OCA\Medientagger\Notification\Notifier;
use OCA\Medientagger\Search\TagSearchProvider;
use OCP\AppFramework\App;
use OCP\AppFramework\Bootstrap\IBootContext;
use OCP\AppFramework\Bootstrap\IBootstrap;
use OCP\AppFramework\Bootstrap\IRegistrationContext;
use OCP\AppFramework\Http\Events\BeforeTemplateRenderedEvent;
use OCP\User\Events\UserDeletedEvent;

final class Application extends App implements IBootstrap {
	public const string APP_ID = 'medientagger';

	/** The occ commands of this app in the public README, also named in appinfo/info.xml (documentation/admin). */
	public const string ADMIN_DOCUMENTATION = 'https://github.com/Liwindo/media-tagger#server-app-administration';

	/**
	 * The part of the project page for people who have the server app already: what the Windows app needs and its
	 * download, in German for a German user, otherwise in English.
	 */
	public static function windowsAppPage(string $languageCode): string {
		$language = strtolower(substr($languageCode, 0, 2));
		return 'https://liwindo.github.io/media-tagger/' . ($language === 'de' ? 'de/' : '') . '#windows-app';
	}

	public function __construct(array $urlParams = []) {
		parent::__construct(self::APP_ID, $urlParams);
	}

	#[\Override]
	public function register(IRegistrationContext $context): void {
		$context->registerSearchProvider(TagSearchProvider::class);
		$context->registerEventListener(UserDeletedEvent::class, UserDeletedListener::class);
		// the "Media Tagger" tab in the Files sidebar: script + texts only on the Files app's page
		$context->registerEventListener(BeforeTemplateRenderedEvent::class, FilesSidebarListener::class);
		// text of the notice the install step stores for the admins
		$context->registerNotifierService(Notifier::class);
	}

	#[\Override]
	public function boot(IBootContext $context): void {
	}
}
