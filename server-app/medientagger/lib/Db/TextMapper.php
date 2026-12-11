<?php

declare(strict_types=1);

namespace OCA\Medientagger\Db;

use OCP\DB\QueryBuilder\IQueryBuilder;
use OCP\IDBConnection;

/**
 * Data access for the private image texts (text the desktop app read in an image), one row per user and file.
 * DescriptionMapper stores the descriptions (one sentence per file) the same way in a table of their own: every
 * query names static::TABLE.
 *
 * SECURITY: like TagMapper, every user-facing method takes the user id as an explicit parameter and every query is
 * restricted by it. Callers take the user id from the authenticated token or session, never from request input.
 *
 * @psalm-suppress ClassMustBeFinal Not final: mocked in unit tests and extended by DescriptionMapper.
 */
class TextMapper {
	public const string TABLE = 'medientagger_texts';

	public function __construct(
		private IDBConnection $db,
	) {
	}

	/**
	 * Stores the text of a file (insert or replace).
	 *
	 * @return bool true if something changed, false if the same text was already stored
	 */
	public function set(string $userId, int $fileId, string $text, string $textLc, int $now): bool {
		$current = $this->getTextsForFiles($userId, [$fileId]);
		if (($current[$fileId] ?? null) === $text) {
			return false;
		}
		if (isset($current[$fileId])) {
			$qb = $this->db->getQueryBuilder();
			$qb->update(static::TABLE)
				->set('text', $qb->createNamedParameter($text))
				->set('text_lc', $qb->createNamedParameter($textLc))
				->set('updated_at', $qb->createNamedParameter($now, IQueryBuilder::PARAM_INT))
				->where($qb->expr()->eq('user_id', $qb->createNamedParameter($userId)))
				->andWhere($qb->expr()->eq('file_id', $qb->createNamedParameter($fileId, IQueryBuilder::PARAM_INT)));
			return $qb->executeStatement() > 0;
		}
		return $this->db->insertIgnoreConflict(static::TABLE, [
			'user_id' => $userId,
			'file_id' => $fileId,
			'text' => $text,
			'text_lc' => $textLc,
			'updated_at' => $now,
		]) === 1;
	}

	/** @return int number of removed rows (0 or 1) */
	public function remove(string $userId, int $fileId): int {
		$qb = $this->db->getQueryBuilder();
		$qb->delete(static::TABLE)
			->where($qb->expr()->eq('user_id', $qb->createNamedParameter($userId)))
			->andWhere($qb->expr()->eq('file_id', $qb->createNamedParameter($fileId, IQueryBuilder::PARAM_INT)));
		return $qb->executeStatement();
	}

	/**
	 * File ids (newest id first) of this user's files whose text has a word starting with $termLc.
	 * The search form starts every word with a space (TextValidator::searchForm), so this is a plain LIKE.
	 *
	 * @return list<int>
	 */
	public function findFileIdsByWordPrefix(string $userId, string $termLc, int $max): array {
		$qb = $this->db->getQueryBuilder();
		$qb->select('file_id')
			->from(static::TABLE)
			->where($qb->expr()->eq('user_id', $qb->createNamedParameter($userId)))
			->andWhere($qb->expr()->like('text_lc', $qb->createNamedParameter('% ' . $this->db->escapeLikeParameter($termLc) . '%')))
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
	 * Those of $fileIds (order kept) whose text of this user has a word starting with $termLc (see
	 * TagMapper::filterFileIdsByTagPrefix).
	 *
	 * @param list<int> $fileIds
	 * @return list<int>
	 */
	public function filterFileIdsByWordPrefix(string $userId, string $termLc, array $fileIds): array {
		$found = [];
		foreach (array_chunk($fileIds, 500) as $chunk) {
			$qb = $this->db->getQueryBuilder();
			$qb->select('file_id')
				->from(static::TABLE)
				->where($qb->expr()->eq('user_id', $qb->createNamedParameter($userId)))
				->andWhere($qb->expr()->in('file_id', $qb->createNamedParameter($chunk, IQueryBuilder::PARAM_INT_ARRAY)))
				->andWhere($qb->expr()->like('text_lc', $qb->createNamedParameter('% ' . $this->db->escapeLikeParameter($termLc) . '%')));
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
	 * @return array<int, string> fileId => text
	 */
	public function getTextsForFiles(string $userId, array $fileIds): array {
		$out = [];
		foreach (array_chunk($fileIds, 500) as $chunk) {
			$qb = $this->db->getQueryBuilder();
			$qb->select('file_id', 'text')
				->from(static::TABLE)
				->where($qb->expr()->eq('user_id', $qb->createNamedParameter($userId)))
				->andWhere($qb->expr()->in('file_id', $qb->createNamedParameter($chunk, IQueryBuilder::PARAM_INT_ARRAY)));
			$result = $qb->executeQuery();
			/** @var array{file_id: int|string, text: string} $row */
			while (($row = $result->fetch()) !== false) {
				$out[(int)$row['file_id']] = (string)$row['text'];
			}
			$result->closeCursor();
		}
		return $out;
	}

	public function countForUser(string $userId): int {
		$qb = $this->db->getQueryBuilder();
		$qb->select($qb->func()->count('*', 'n'))
			->from(static::TABLE)
			->where($qb->expr()->eq('user_id', $qb->createNamedParameter($userId)));
		$result = $qb->executeQuery();
		$n = (int)$result->fetchOne();
		$result->closeCursor();
		return $n;
	}

	/** @return int number of removed rows */
	public function deleteAllForUser(string $userId): int {
		$qb = $this->db->getQueryBuilder();
		$qb->delete(static::TABLE)
			->where($qb->expr()->eq('user_id', $qb->createNamedParameter($userId)));
		return $qb->executeStatement();
	}

	/** @return int number of removed rows (all users) */
	public function deleteAll(): int {
		$qb = $this->db->getQueryBuilder();
		$qb->delete(static::TABLE);
		return $qb->executeStatement();
	}

	/**
	 * Distinct file ids with a text greater than $afterId, ascending (for batch cleanup).
	 *
	 * @return list<int>
	 */
	public function getDistinctFileIdsAfter(int $afterId, int $limit): array {
		$qb = $this->db->getQueryBuilder();
		$qb->selectDistinct('file_id')
			->from(static::TABLE)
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
		$qb->delete(static::TABLE)
			->where($qb->expr()->in('file_id', $qb->createNamedParameter($fileIds, IQueryBuilder::PARAM_INT_ARRAY)));
		return $qb->executeStatement();
	}
}
