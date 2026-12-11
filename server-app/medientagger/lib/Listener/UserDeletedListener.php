<?php

declare(strict_types=1);

namespace OCA\Medientagger\Listener;

use OCA\Medientagger\Db\DescriptionMapper;
use OCA\Medientagger\Db\TagMapper;
use OCA\Medientagger\Db\TextMapper;
use OCA\Medientagger\Db\TokenMapper;
use OCP\EventDispatcher\Event;
use OCP\EventDispatcher\IEventListener;
use OCP\User\Events\UserDeletedEvent;

/**
 * Removes all tags, descriptions, image texts and the API tokens of a deleted user.
 *
 * @template-implements IEventListener<Event>
 */
final class UserDeletedListener implements IEventListener {
	public function __construct(
		private TagMapper $tags,
		private TokenMapper $tokens,
		private TextMapper $texts,
		private DescriptionMapper $descriptions,
	) {
	}

	#[\Override]
	public function handle(Event $event): void {
		if (!($event instanceof UserDeletedEvent)) {
			return;
		}
		$uid = $event->getUid();
		$this->tags->deleteAllForUser($uid);
		$this->texts->deleteAllForUser($uid);
		$this->descriptions->deleteAllForUser($uid);
		$this->tokens->deleteForUser($uid);
	}
}
