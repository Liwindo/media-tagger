<?php

declare(strict_types=1);

namespace OCA\Medientagger\Service;

use OCA\Medientagger\Db\DescriptionMapper;
use OCP\AppFramework\Utility\ITimeFactory;
use OCP\Files\IRootFolder;

/**
 * Private descriptions behind the API (0.6.0): one sentence per file about what the image shows. Same input, checks
 * and limits as the image texts (TextService), stored by DescriptionMapper.
 *
 * Each sentence has a source (1.0.0): 'ai' from the models, 'manual' written by the user in the desktop app; an item
 * without one is 'ai' (desktop apps before 1.0.0). Like with the tags, the models never take what is the user's: a
 * sentence with 'ai' neither replaces nor removes one with 'manual' (the answer is "unchanged"); 'manual' replaces and
 * removes both.
 *
 * @psalm-suppress ClassMustBeFinal Not final: mocked in unit tests.
 */
class DescriptionService extends TextService {
	protected const string FIELD = 'descriptions';
	protected const bool SOURCES = true;

	public function __construct(
		private DescriptionMapper $descriptions,
		IRootFolder $rootFolder,
		ITimeFactory $time,
	) {
		parent::__construct($descriptions, $rootFolder, $time);
	}

	#[\Override]
	protected function store(string $userId, int $fileId, string $text, string $textLc, string $source, int $now): string {
		$current = $this->descriptions->getEntriesForFiles($userId, [$fileId])[$fileId] ?? null;
		if ($source === DescriptionMapper::SOURCE_AI && $current !== null && $current['source'] === DescriptionMapper::SOURCE_MANUAL) {
			return 'unchanged'; // the user's own sentence stays
		}
		if ($text === '') {
			return $this->descriptions->removeWithSource($userId, $fileId, $source) > 0 ? 'removed' : 'unchanged';
		}
		return $this->descriptions->setWithSource($userId, $fileId, $text, $textLc, $source, $now) ? 'stored' : 'unchanged';
	}
}
