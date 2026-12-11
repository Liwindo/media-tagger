<?php

declare(strict_types=1);

namespace OCA\Medientagger\Service;

use OCA\Medientagger\Db\DescriptionMapper;
use OCA\Medientagger\Db\TagMapper;
use OCA\Medientagger\Db\TextMapper;
use OCP\Files\Cache\IFileAccess;

/**
 * Removes tag, description and image-text rows of files that no longer exist (permanently deleted).
 *
 * Existence is asked through the public file cache API (OCP\Files\Cache\IFileAccess, since NC 29) - not by reading
 * the core table, whose layout is not public (app store rule). Files in the trash bin keep their file
 * cache row and id (Nextcloud moves them into files_trashbin/ of the same storage), so their tags, descriptions and
 * texts survive a restore.
 */
final class CleanupService {
	public const int BATCH = 1000;

	public function __construct(
		private TagMapper $mapper,
		private TextMapper $texts,
		private IFileAccess $files,
		private DescriptionMapper $descriptions,
	) {
	}

	/** @return int number of removed rows (tags, descriptions and texts) */
	public function removeOrphans(): int {
		return $this->sweep($this->mapper->getDistinctFileIdsAfter(...), $this->mapper->deleteByFileIds(...))
			+ $this->sweep($this->texts->getDistinctFileIdsAfter(...), $this->texts->deleteByFileIds(...))
			+ $this->sweep($this->descriptions->getDistinctFileIdsAfter(...), $this->descriptions->deleteByFileIds(...));
	}

	/**
	 * @param callable(int, int): list<int> $idsAfter
	 * @param callable(list<int>): int $delete
	 */
	private function sweep(callable $idsAfter, callable $delete): int {
		$removed = 0;
		$after = 0;
		while (true) {
			$ids = $idsAfter($after, self::BATCH);
			if ($ids === []) {
				break;
			}
			$existing = [];
			foreach ($this->files->getByFileIds($ids) as $entry) {
				$existing[$entry->getId()] = true;
			}
			$missing = array_values(array_filter($ids, static fn (int $id): bool => !isset($existing[$id])));
			$removed += $delete($missing);
			$after = $ids[count($ids) - 1];
		}
		return $removed;
	}
}
