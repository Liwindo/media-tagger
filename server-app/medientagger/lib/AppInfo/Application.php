<?php

declare(strict_types=1);

namespace OCA\Medientagger\AppInfo;

use OCA\Medientagger\Listener\FilesSidebarListener;
use OCA\Medientagger\Listener\UserDeletedListener;
use OCA\Medientagger\Search\TagSearchProvider;
use OCP\AppFramework\App;
use OCP\AppFramework\Bootstrap\IBootContext;
use OCP\AppFramework\Bootstrap\IBootstrap;
use OCP\AppFramework\Bootstrap\IRegistrationContext;
use OCP\AppFramework\Http\Events\BeforeTemplateRenderedEvent;
use OCP\User\Events\UserDeletedEvent;

final class Application extends App implements IBootstrap {
	public const string APP_ID = 'medientagger';

	public function __construct(array $urlParams = []) {
		parent::__construct(self::APP_ID, $urlParams);
	}

	#[\Override]
	public function register(IRegistrationContext $context): void {
		$context->registerSearchProvider(TagSearchProvider::class);
		$context->registerEventListener(UserDeletedEvent::class, UserDeletedListener::class);
		// the "Media Tagger" tab in the Files sidebar: script + texts only on the Files app's page
		$context->registerEventListener(BeforeTemplateRenderedEvent::class, FilesSidebarListener::class);
	}

	#[\Override]
	public function boot(IBootContext $context): void {
	}
}
