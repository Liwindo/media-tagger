<?php

declare(strict_types=1);

namespace OCA\Medientagger\BackgroundJob;

use OCA\Medientagger\Service\CleanupService;
use OCP\AppFramework\Utility\ITimeFactory;
use OCP\BackgroundJob\IJob;
use OCP\BackgroundJob\TimedJob;
use Psr\Log\LoggerInterface;

/** Daily removal of tags, descriptions and image texts whose files were permanently deleted. */
final class CleanupJob extends TimedJob {
	public function __construct(
		ITimeFactory $time,
		private CleanupService $cleanup,
		private LoggerInterface $logger,
	) {
		parent::__construct($time);
		$this->setInterval(24 * 60 * 60);
		$this->setTimeSensitivity(IJob::TIME_INSENSITIVE);
	}

	#[\Override]
	protected function run(mixed $argument): void {
		$n = $this->cleanup->removeOrphans();
		if ($n > 0) {
			$this->logger->info('medientagger: removed {n} tags, descriptions and texts of deleted files', ['n' => $n, 'app' => 'medientagger']);
		}
	}
}
