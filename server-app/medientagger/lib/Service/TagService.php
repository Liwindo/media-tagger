<?php

declare(strict_types=1);

namespace OCA\Medientagger\Service;

use InvalidArgumentException;
use OCA\Medientagger\Db\TagMapper;
use OCP\AppFramework\Utility\ITimeFactory;
use OCP\Files\File;
use OCP\Files\Folder;
use OCP\Files\IRootFolder;
use OCP\Files\InvalidPathException;
use OCP\Files\NotFoundException;
use OCP\Files\NotPermittedException;

/**
 * Business logic behind the API. All input arrives as untrusted `mixed` and is
 * validated here. The user id always comes from the authenticated token.
 *
 * Rules:
 *  - Every file id is checked against the user's own folder before reading or writing.
 *  - source=ai can add tags and remove only AI tags; it never touches manual tags.
 *  - source=manual can add (upgrading an existing AI tag to manual) and remove any tag.
 *
 * @psalm-suppress ClassMustBeFinal Not final: mocked in unit tests.
 */
class TagService {
	public const int MAX_PATHS = 500;
	public const int MAX_FILE_IDS = 1000;
	public const int MAX_CHANGES = 500;
	public const int MAX_TAGS_PER_CHANGE = 50;
	public const int MAX_PATH_LENGTH = 4096;

	public function __construct(
		private TagMapper $mapper,
		private IRootFolder $rootFolder,
		private ITimeFactory $time,
	) {
	}

	/**
	 * Resolves user-relative paths to file info. Unknown paths, folders and invalid paths map to null.
	 * size/mtime/etag let the client tell whether the server already has the current version
	 * of a file (i.e. whether the sync client has finished uploading it).
	 *
	 * @return array<string, array{id: int, size: int, mtime: int, etag: string}|null>
	 * @throws InvalidArgumentException on malformed input
	 */
	public function resolve(string $userId, mixed $paths): array {
		$paths = self::stringList($paths, self::MAX_PATHS, 'paths');
		$userFolder = $this->rootFolder->getUserFolder($userId);
		$out = [];
		foreach ($paths as $path) {
			$out[$path] = self::isSafePath($path) ? $this->fileInfoForPath($userFolder, $path) : null;
		}
		return $out;
	}

	/**
	 * Tags of accessible files. Inaccessible/unknown ids are omitted.
	 *
	 * @return array<int, list<array{tag: string, source: string}>>
	 * @throws InvalidArgumentException on malformed input
	 */
	public function query(string $userId, mixed $fileIds): array {
		$ids = self::intList($fileIds, self::MAX_FILE_IDS, 'fileIds');
		$userFolder = $this->rootFolder->getUserFolder($userId);
		$accessible = array_values(array_filter($ids, static fn (int $id): bool => $userFolder->getFirstNodeById($id) instanceof File));
		return $this->mapper->getTagsWithSourceForFiles($userId, $accessible);
	}

	/**
	 * Applies tag additions/removals.
	 *
	 * @return list<array{fileId: int, added: list<string>, removed: list<string>, unchanged: list<string>, error?: string}>
	 * @throws InvalidArgumentException on malformed input (whole request rejected, nothing written)
	 */
	public function apply(string $userId, mixed $changes, mixed $source): array {
		if ($source !== TagMapper::SOURCE_AI && $source !== TagMapper::SOURCE_MANUAL) {
			throw new InvalidArgumentException('source must be "ai" or "manual"');
		}
		$parsed = self::parseChanges($changes);

		$userFolder = $this->rootFolder->getUserFolder($userId);
		$now = $this->time->getTime();
		$results = [];
		foreach ($parsed as $change) {
			$fileId = $change['fileId'];
			$result = ['fileId' => $fileId, 'added' => [], 'removed' => [], 'unchanged' => []];
			if (!($userFolder->getFirstNodeById($fileId) instanceof File)) {
				$result['error'] = 'not_accessible';
				$results[] = $result;
				continue;
			}
			foreach ($change['add'] as [$tag, $tagLc]) {
				if ($this->mapper->addTag($userId, $fileId, $tag, $tagLc, $source, $now)) {
					$result['added'][] = $tag;
				} elseif ($source === TagMapper::SOURCE_MANUAL && $this->mapper->upgradeToManual($userId, $fileId, $tagLc)) {
					$result['added'][] = $tag;
				} else {
					$result['unchanged'][] = $tag;
				}
			}
			foreach ($change['remove'] as [$tag, $tagLc]) {
				$onlySource = $source === TagMapper::SOURCE_AI ? TagMapper::SOURCE_AI : null;
				if ($this->mapper->removeTag($userId, $fileId, $tagLc, $onlySource) > 0) {
					$result['removed'][] = $tag;
				} else {
					$result['unchanged'][] = $tag;
				}
			}
			$results[] = $result;
		}
		return $results;
	}

	/**
	 * @return list<array{fileId: int, add: list<array{0: string, 1: string}>, remove: list<array{0: string, 1: string}>}>
	 */
	private static function parseChanges(mixed $changes): array {
		if (!is_array($changes) || !array_is_list($changes) || $changes === [] || count($changes) > self::MAX_CHANGES) {
			throw new InvalidArgumentException('changes must be a non-empty list of at most ' . self::MAX_CHANGES . ' items');
		}
		$out = [];
		foreach ($changes as $c) {
			if (!is_array($c) || !isset($c['fileId']) || !is_int($c['fileId']) || $c['fileId'] <= 0) {
				throw new InvalidArgumentException('each change needs a positive integer fileId');
			}
			$add = self::normalizedTags($c['add'] ?? [], 'add');
			$remove = self::normalizedTags($c['remove'] ?? [], 'remove');
			if (count($add) + count($remove) > self::MAX_TAGS_PER_CHANGE) {
				throw new InvalidArgumentException('too many tags in one change');
			}
			$out[] = ['fileId' => $c['fileId'], 'add' => $add, 'remove' => $remove];
		}
		return $out;
	}

	/** @return list<array{0: string, 1: string}> */
	private static function normalizedTags(mixed $tags, string $field): array {
		$list = self::stringList($tags, self::MAX_TAGS_PER_CHANGE, $field, allowEmpty: true);
		// TagValidator throws InvalidArgumentException -> whole request rejected.
		return array_map(static fn (string $t): array => TagValidator::normalizeTag($t), $list);
	}

	/** @return list<string> */
	private static function stringList(mixed $value, int $max, string $field, bool $allowEmpty = false): array {
		if (!is_array($value) || !array_is_list($value) || (!$allowEmpty && $value === []) || count($value) > $max) {
			throw new InvalidArgumentException("$field must be a list of at most $max strings");
		}
		foreach ($value as $v) {
			if (!is_string($v)) {
				throw new InvalidArgumentException("$field must contain only strings");
			}
		}
		/** @var list<string> $value */
		return $value;
	}

	/** @return list<int> */
	private static function intList(mixed $value, int $max, string $field): array {
		if (!is_array($value) || !array_is_list($value) || $value === [] || count($value) > $max) {
			throw new InvalidArgumentException("$field must be a list of at most $max integers");
		}
		foreach ($value as $v) {
			if (!is_int($v) || $v <= 0) {
				throw new InvalidArgumentException("$field must contain only positive integers");
			}
		}
		/** @var list<int> $value */
		return array_values(array_unique($value));
	}

	/** Rejects control characters, '..' segments and over-long paths (defense in depth on top of Nextcloud's own checks). */
	public static function isSafePath(string $path): bool {
		if ($path === '' || strlen($path) > self::MAX_PATH_LENGTH || preg_match('/\p{Cc}/u', $path) !== 0) {
			return false;
		}
		foreach (explode('/', str_replace('\\', '/', $path)) as $segment) {
			if ($segment === '..') {
				return false;
			}
		}
		return true;
	}

	/** @return array{id: int, size: int, mtime: int, etag: string}|null */
	private function fileInfoForPath(Folder $userFolder, string $path): ?array {
		try {
			$node = $userFolder->get($path);
		} catch (NotFoundException|NotPermittedException|InvalidPathException) {
			return null;
		}
		if (!($node instanceof File)) {
			return null;
		}
		return ['id' => $node->getId(), 'size' => (int)$node->getSize(), 'mtime' => $node->getMTime(), 'etag' => $node->getEtag()];
	}
}
