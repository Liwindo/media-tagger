<?php

declare(strict_types=1);

namespace OCA\Medientagger\Db;

use OCP\DB\QueryBuilder\IQueryBuilder;
use OCP\IDBConnection;

/**
 * Data access for private tags.
 *
 * SECURITY: every user-facing method takes the user id as an explicit parameter
 * and every query is restricted by it. Callers must take the user id from the
 * authenticated session/token, never from request input.
 *
 * @psalm-suppress ClassMustBeFinal Not final: mocked in unit tests.
 */
class TagMapper {
	public const string TABLE = 'medientagger_tags';
	public const string SOURCE_AI = 'ai';
	public const string SOURCE_MANUAL = 'manual';

	public function __construct(
		private IDBConnection $db,
	) {
	}

	/** @return bool true if the tag was newly added, false if it already existed (any source) */
	public function addTag(string $userId, int $fileId, string $tag, string $tagLc, string $source, int $now): bool {
		return $this->db->insertIgnoreConflict(self::TABLE, [
			'user_id' => $userId,
			'file_id' => $fileId,
			'tag' => $tag,
			'tag_lc' => $tagLc,
			'source' => $source,
			'created_at' => $now,
		]) === 1;
	}

	/**
	 * Turns an existing AI tag into a manual one (manual decisions win).
	 *
	 * @return bool true if a row was changed
	 */
	public function upgradeToManual(string $userId, int $fileId, string $tagLc): bool {
		$qb = $this->db->getQueryBuilder();
		$qb->update(self::TABLE)
			->set('source', $qb->createNamedParameter(self::SOURCE_MANUAL))
			->where($qb->expr()->eq('user_id', $qb->createNamedParameter($userId)))
			->andWhere($qb->expr()->eq('file_id', $qb->createNamedParameter($fileId, IQueryBuilder::PARAM_INT)))
			->andWhere($qb->expr()->eq('tag_lc', $qb->createNamedParameter($tagLc)))
			->andWhere($qb->expr()->eq('source', $qb->createNamedParameter(self::SOURCE_AI)));
		return $qb->executeStatement() > 0;
	}

	/**
	 * Removes a tag. With $onlySource set, only a row with that source is removed
	 * (used so AI runs can never remove manual tags).
	 *
	 * @return int number of removed rows
	 */
	public function removeTag(string $userId, int $fileId, string $tagLc, ?string $onlySource = null): int {
		$qb = $this->db->getQueryBuilder();
		$qb->delete(self::TABLE)
			->where($qb->expr()->eq('user_id', $qb->createNamedParameter($userId)))
			->andWhere($qb->expr()->eq('file_id', $qb->createNamedParameter($fileId, IQueryBuilder::PARAM_INT)))
			->andWhere($qb->expr()->eq('tag_lc', $qb->createNamedParameter($tagLc)));
		if ($onlySource !== null) {
			$qb->andWhere($qb->expr()->eq('source', $qb->createNamedParameter($onlySource)));
		}
		return $qb->executeStatement();
	}

	/**
	 * File ids (newest id first) of this user's files that have a tag starting with $termLc.
	 *
	 * @return list<int>
	 */
	public function findFileIdsByTagPrefix(string $userId, string $termLc, int $max): array {
		$qb = $this->db->getQueryBuilder();
		$qb->selectDistinct('file_id')
			->from(self::TABLE)
			->where($qb->expr()->eq('user_id', $qb->createNamedParameter($userId)))
			->andWhere($qb->expr()->like('tag_lc', $qb->createNamedParameter($this->db->escapeLikeParameter($termLc) . '%')))
			->orderBy('file_id', 'DESC')
			->setMaxResults($max);
		$result = $qb->executeQuery();
		$ids = [];
		/** @var array{file_id: int|string} $row */
		while (($row = $result->fetch()) !== false) {
			$ids[] = (int)$row['file_id'];
		}
		$result->closeCursor();
		return $ids;
	}

	/**
	 * Those of $fileIds (order kept) that have a tag of this user starting with $termLc. Used by the search when a
	 * term hit more files than findFileIdsByTagPrefix returns, so a narrower term can be checked against it completely.
	 *
	 * @param list<int> $fileIds
	 * @return list<int>
	 */
	public function filterFileIdsByTagPrefix(string $userId, string $termLc, array $fileIds): array {
		$found = [];
		foreach (array_chunk($fileIds, 500) as $chunk) {
			$qb = $this->db->getQueryBuilder();
			$qb->selectDistinct('file_id')
				->from(self::TABLE)
				->where($qb->expr()->eq('user_id', $qb->createNamedParameter($userId)))
				->andWhere($qb->expr()->in('file_id', $qb->createNamedParameter($chunk, IQueryBuilder::PARAM_INT_ARRAY)))
				->andWhere($qb->expr()->like('tag_lc', $qb->createNamedParameter($this->db->escapeLikeParameter($termLc) . '%')));
			$result = $qb->executeQuery();
			/** @var array{file_id: int|string} $row */
			while (($row = $result->fetch()) !== false) {
				$found[(int)$row['file_id']] = true;
			}
			$result->closeCursor();
		}
		return array_values(array_filter($fileIds, static fn (int $id): bool => isset($found[$id])));
	}

	/**
	 * @param list<int> $fileIds
	 * @return array<int, list<string>> fileId => display tags (sorted)
	 */
	public function getTagsForFiles(string $userId, array $fileIds): array {
		$out = [];
		foreach ($this->getTagsWithSourceForFiles($userId, $fileIds) as $fileId => $tags) {
			$out[$fileId] = array_map(static fn (array $t): string => $t['tag'], $tags);
		}
		return $out;
	}

	/**
	 * @param list<int> $fileIds
	 * @return array<int, list<array{tag: string, source: string}>> fileId => tags (sorted)
	 */
	public function getTagsWithSourceForFiles(string $userId, array $fileIds): array {
		$out = [];
		foreach (array_chunk($fileIds, 500) as $chunk) {
			$qb = $this->db->getQueryBuilder();
			$qb->select('file_id', 'tag', 'source')
				->from(self::TABLE)
				->where($qb->expr()->eq('user_id', $qb->createNamedParameter($userId)))
				->andWhere($qb->expr()->in('file_id', $qb->createNamedParameter($chunk, IQueryBuilder::PARAM_INT_ARRAY)))
				->orderBy('tag_lc', 'ASC');
			$result = $qb->executeQuery();
			/** @var array{file_id: int|string, tag: string, source: string} $row */
			while (($row = $result->fetch()) !== false) {
				$out[(int)$row['file_id']][] = ['tag' => (string)$row['tag'], 'source' => (string)$row['source']];
			}
			$result->closeCursor();
		}
		return $out;
	}

	/** @return int number of removed rows */
	public function deleteAllForUser(string $userId): int {
		$qb = $this->db->getQueryBuilder();
		$qb->delete(self::TABLE)
			->where($qb->expr()->eq('user_id', $qb->createNamedParameter($userId)));
		return $qb->executeStatement();
	}

	/** Number of the user's tags with this source ('ai' or 'manual'). */
	public function countForUser(string $userId, string $source): int {
		$qb = $this->db->getQueryBuilder();
		$qb->select($qb->func()->count('*', 'n'))
			->from(self::TABLE)
			->where($qb->expr()->eq('user_id', $qb->createNamedParameter($userId)))
			->andWhere($qb->expr()->eq('source', $qb->createNamedParameter($source)));
		$result = $qb->executeQuery();
		$n = (int)$result->fetchOne();
		$result->closeCursor();
		return $n;
	}

	/** @return list<string> the users that have AI tags */
	public function userIdsWithAiTags(): array {
		$qb = $this->db->getQueryBuilder();
		$qb->selectDistinct('user_id')
			->from(self::TABLE)
			->where($qb->expr()->eq('source', $qb->createNamedParameter(self::SOURCE_AI)));
		$result = $qb->executeQuery();
		$ids = [];
		while (($uid = $result->fetchOne()) !== false) {
			$ids[] = (string)$uid;
		}
		$result->closeCursor();
		return $ids;
	}

	/**
	 * Removes the user's AI tags; manual tags (set or taken over by the user) stay.
	 *
	 * @return int number of removed rows
	 */
	public function deleteAiForUser(string $userId): int {
		$qb = $this->db->getQueryBuilder();
		$qb->delete(self::TABLE)
			->where($qb->expr()->eq('user_id', $qb->createNamedParameter($userId)))
			->andWhere($qb->expr()->eq('source', $qb->createNamedParameter(self::SOURCE_AI)));
		return $qb->executeStatement();
	}

	/** @return int number of removed rows (all users) */
	public function deleteAll(): int {
		$qb = $this->db->getQueryBuilder();
		$qb->delete(self::TABLE);
		return $qb->executeStatement();
	}

	/**
	 * Distinct tagged file ids greater than $afterId, ascending (for batch cleanup).
	 *
	 * @return list<int>
	 */
	public function getDistinctFileIdsAfter(int $afterId, int $limit): array {
		$qb = $this->db->getQueryBuilder();
		$qb->selectDistinct('file_id')
			->from(self::TABLE)
			->where($qb->expr()->gt('file_id', $qb->createNamedParameter($afterId, IQueryBuilder::PARAM_INT)))
			->orderBy('file_id', 'ASC')
			->setMaxResults($limit);
		$result = $qb->executeQuery();
		$ids = [];
		/** @var array{file_id: int|string} $row */
		while (($row = $result->fetch()) !== false) {
			$ids[] = (int)$row['file_id'];
		}
		$result->closeCursor();
		return $ids;
	}

	/**
	 * @param list<int> $fileIds
	 * @return int number of removed rows (all users)
	 */
	public function deleteByFileIds(array $fileIds): int {
		if ($fileIds === []) {
			return 0;
		}
		$qb = $this->db->getQueryBuilder();
		$qb->delete(self::TABLE)
			->where($qb->expr()->in('file_id', $qb->createNamedParameter($fileIds, IQueryBuilder::PARAM_INT_ARRAY)));
		return $qb->executeStatement();
	}

	/**
	 * Intersection of several id lists, keeping the order of the first list.
	 *
	 * @param list<list<int>> $lists
	 * @return list<int>
	 */
	public static function intersectOrdered(array $lists): array {
		if ($lists === []) {
			return [];
		}
		$result = array_shift($lists);
		foreach ($lists as $list) {
			$set = array_flip($list);
			$result = array_values(array_filter($result, static fn (int $id): bool => isset($set[$id])));
		}
		return $result;
	}
}
