<?php

declare(strict_types=1);

namespace OCA\Medientagger\Db;

use OCP\DB\QueryBuilder\IQueryBuilder;
use OCP\IDBConnection;

/**
 * Data access for the private descriptions: one sentence per user and file about what the image shows. Same rows,
 * search form and rules as the image texts (TextMapper), in a table of its own, so that the desktop app can replace
 * either one without touching the other. Each row also has a source (1.0.0): written by the models ('ai') or by the
 * user in the desktop app ('manual'); DescriptionService decides which may replace or remove which.
 *
 * @psalm-suppress ClassMustBeFinal Not final: mocked in unit tests.
 */
class DescriptionMapper extends TextMapper {
	public const string TABLE = 'medientagger_descriptions';
	public const string SOURCE_AI = 'ai';
	public const string SOURCE_MANUAL = 'manual';
	public const array SOURCES = [self::SOURCE_AI, self::SOURCE_MANUAL];

	public function __construct(
		private IDBConnection $connection,
	) {
		parent::__construct($connection);
	}

	/**
	 * @param list<int> $fileIds
	 * @return array<int, array{text: string, source: string}> fileId => sentence and source
	 */
	public function getEntriesForFiles(string $userId, array $fileIds): array {
		$out = [];
		foreach (array_chunk($fileIds, 500) as $chunk) {
			$qb = $this->connection->getQueryBuilder();
			$qb->select('file_id', 'text', 'source')
				->from(static::TABLE)
				->where($qb->expr()->eq('user_id', $qb->createNamedParameter($userId)))
				->andWhere($qb->expr()->in('file_id', $qb->createNamedParameter($chunk, IQueryBuilder::PARAM_INT_ARRAY)));
			$result = $qb->executeQuery();
			/** @var array{file_id: int|string, text: string, source: string} $row */
			while (($row = $result->fetch()) !== false) {
				$out[(int)$row['file_id']] = ['text' => (string)$row['text'], 'source' => (string)$row['source']];
			}
			$result->closeCursor();
		}
		return $out;
	}

	/**
	 * Stores the sentence of a file with its source (insert or replace). A sentence of the models replaces only one of
	 * the models: the condition is part of the update, so an own sentence another PC wrote after the read stays.
	 *
	 * @return bool true if something changed, false if the same sentence with the same source was already stored
	 */
	public function setWithSource(string $userId, int $fileId, string $text, string $textLc, string $source, int $now): bool {
		$current = $this->getEntriesForFiles($userId, [$fileId])[$fileId] ?? null;
		if ($current !== null && $current['text'] === $text && $current['source'] === $source) {
			return false;
		}
		if ($current !== null) {
			$qb = $this->connection->getQueryBuilder();
			$qb->update(static::TABLE)
				->set('text', $qb->createNamedParameter($text))
				->set('text_lc', $qb->createNamedParameter($textLc))
				->set('source', $qb->createNamedParameter($source))
				->set('updated_at', $qb->createNamedParameter($now, IQueryBuilder::PARAM_INT))
				->where($qb->expr()->eq('user_id', $qb->createNamedParameter($userId)))
				->andWhere($qb->expr()->eq('file_id', $qb->createNamedParameter($fileId, IQueryBuilder::PARAM_INT)));
			if ($source === self::SOURCE_AI) {
				$qb->andWhere($qb->expr()->eq('source', $qb->createNamedParameter(self::SOURCE_AI)));
			}
			return $qb->executeStatement() > 0;
		}
		return $this->connection->insertIgnoreConflict(static::TABLE, [
			'user_id' => $userId,
			'file_id' => $fileId,
			'text' => $text,
			'text_lc' => $textLc,
			'source' => $source,
			'updated_at' => $now,
		]) === 1;
	}

	/**
	 * Removes the sentence of a file; with the source of the models only a sentence of the models (in the same statement,
	 * so an own sentence another PC wrote meanwhile stays).
	 *
	 * @return int number of removed rows
	 */
	public function removeWithSource(string $userId, int $fileId, string $source): int {
		$qb = $this->connection->getQueryBuilder();
		$qb->delete(static::TABLE)
			->where($qb->expr()->eq('user_id', $qb->createNamedParameter($userId)))
			->andWhere($qb->expr()->eq('file_id', $qb->createNamedParameter($fileId, IQueryBuilder::PARAM_INT)));
		if ($source === self::SOURCE_AI) {
			$qb->andWhere($qb->expr()->eq('source', $qb->createNamedParameter(self::SOURCE_AI)));
		}
		return $qb->executeStatement();
	}

	/** Sentences of this user written by the models (the user's own ones are not AI data). */
	public function countAiForUser(string $userId): int {
		$qb = $this->connection->getQueryBuilder();
		$qb->select($qb->func()->count('*', 'n'))
			->from(static::TABLE)
			->where($qb->expr()->eq('user_id', $qb->createNamedParameter($userId)))
			->andWhere($qb->expr()->eq('source', $qb->createNamedParameter(self::SOURCE_AI)));
		$result = $qb->executeQuery();
		$n = (int)$result->fetchOne();
		$result->closeCursor();
		return $n;
	}

	/**
	 * Removes this user's sentences written by the models; the user's own ones stay.
	 *
	 * @return int number of removed rows
	 */
	public function deleteAiForUser(string $userId): int {
		$qb = $this->connection->getQueryBuilder();
		$qb->delete(static::TABLE)
			->where($qb->expr()->eq('user_id', $qb->createNamedParameter($userId)))
			->andWhere($qb->expr()->eq('source', $qb->createNamedParameter(self::SOURCE_AI)));
		return $qb->executeStatement();
	}
}
