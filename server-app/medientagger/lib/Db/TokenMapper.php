<?php

declare(strict_types=1);

namespace OCA\Medientagger\Db;

use OCP\DB\QueryBuilder\IQueryBuilder;
use OCP\IDBConnection;

/**
 * Storage of API token hashes, one row per token (a user has one token per device). Plain tokens are never stored.
 *
 * @psalm-type DeviceRow = array{id: int, name: ?string, created_at: int, last_used_at: ?int, last_ai_upload_at: ?int}
 * @psalm-suppress ClassMustBeFinal Not final: mocked in unit tests.
 */
class TokenMapper {
	public const string TABLE = 'medientagger_tokens';

	public function __construct(
		private IDBConnection $db,
	) {
	}

	/** Adds a token of the user. @return int the id of the new row */
	public function add(string $userId, string $tokenHash, int $now): int {
		$qb = $this->db->getQueryBuilder();
		$qb->insert(self::TABLE)->values([
			'user_id' => $qb->createNamedParameter($userId),
			'token_hash' => $qb->createNamedParameter($tokenHash),
			'created_at' => $qb->createNamedParameter($now, IQueryBuilder::PARAM_INT),
		]);
		$qb->executeStatement();
		return $qb->getLastInsertId();
	}

	public function countForUser(string $userId): int {
		$qb = $this->db->getQueryBuilder();
		$qb->select($qb->func()->count('id', 'n'))
			->from(self::TABLE)
			->where($qb->expr()->eq('user_id', $qb->createNamedParameter($userId)));
		$result = $qb->executeQuery();
		$n = (int)$result->fetchOne();
		$result->closeCursor();
		return $n;
	}

	/** @return array{id: int, user_id: string, token_hash: string}|null */
	public function findByHash(string $tokenHash): ?array {
		$qb = $this->db->getQueryBuilder();
		$qb->select('id', 'user_id', 'token_hash')
			->from(self::TABLE)
			->where($qb->expr()->eq('token_hash', $qb->createNamedParameter($tokenHash)))
			->setMaxResults(1);
		$result = $qb->executeQuery();
		/** @var array{id: int|string, user_id: string, token_hash: string}|false $row */
		$row = $result->fetch();
		$result->closeCursor();
		return $row === false ? null : ['id' => (int)$row['id'], 'user_id' => $row['user_id'], 'token_hash' => $row['token_hash']];
	}

	/**
	 * The user's tokens (devices), oldest first - deliberately WITHOUT the hash: the settings page and the desktop app
	 * see only names and times (a token is shown once when it is created, nothing can read it back afterwards).
	 *
	 * @return list<DeviceRow>
	 */
	public function findForUser(string $userId): array {
		$qb = $this->db->getQueryBuilder();
		$qb->select('id', 'name', 'created_at', 'last_used_at', 'last_ai_upload_at')
			->from(self::TABLE)
			->where($qb->expr()->eq('user_id', $qb->createNamedParameter($userId)))
			->orderBy('created_at', 'ASC')
			->addOrderBy('id', 'ASC');
		$result = $qb->executeQuery();
		$rows = [];
		/** @var array{id: int|string, name: ?string, created_at: int|string, last_used_at: int|string|null, last_ai_upload_at: int|string|null} $row */
		foreach ($result->fetchAll() as $row) {
			$rows[] = [
				'id' => (int)$row['id'],
				'name' => $row['name'] === null || $row['name'] === '' ? null : $row['name'],
				'created_at' => (int)$row['created_at'],
				'last_used_at' => $row['last_used_at'] === null ? null : (int)$row['last_used_at'],
				'last_ai_upload_at' => $row['last_ai_upload_at'] === null ? null : (int)$row['last_ai_upload_at'],
			];
		}
		$result->closeCursor();
		return $rows;
	}

	public function touch(int $id, int $now): void {
		$this->setTime($id, 'last_used_at', $now);
	}

	/** The device of this token uploaded AI tags or image texts. */
	public function markAiUpload(int $id, int $now): void {
		$this->setTime($id, 'last_ai_upload_at', $now);
	}

	private function setTime(int $id, string $column, int $now): void {
		$qb = $this->db->getQueryBuilder();
		$qb->update(self::TABLE)
			->set($column, $qb->createNamedParameter($now, IQueryBuilder::PARAM_INT))
			->where($qb->expr()->eq('id', $qb->createNamedParameter($id, IQueryBuilder::PARAM_INT)));
		$qb->executeStatement();
	}

	/** Renames a token of the user (the user id is part of the condition: nobody renames another user's token). */
	public function rename(string $userId, int $id, string $name): bool {
		$qb = $this->db->getQueryBuilder();
		$qb->update(self::TABLE)
			->set('name', $qb->createNamedParameter($name))
			->where($qb->expr()->eq('id', $qb->createNamedParameter($id, IQueryBuilder::PARAM_INT)))
			->andWhere($qb->expr()->eq('user_id', $qb->createNamedParameter($userId)));
		return $qb->executeStatement() > 0;
	}

	/** Names a token only while it has no name - a name the user chose is never overwritten by the desktop app. */
	public function nameIfUnnamed(int $id, string $name): bool {
		$qb = $this->db->getQueryBuilder();
		$qb->update(self::TABLE)
			->set('name', $qb->createNamedParameter($name))
			->where($qb->expr()->eq('id', $qb->createNamedParameter($id, IQueryBuilder::PARAM_INT)))
			->andWhere($qb->expr()->isNull('name'));
		return $qb->executeStatement() > 0;
	}

	/** Removes one token of the user. */
	public function deleteOne(string $userId, int $id): bool {
		$qb = $this->db->getQueryBuilder();
		$qb->delete(self::TABLE)
			->where($qb->expr()->eq('id', $qb->createNamedParameter($id, IQueryBuilder::PARAM_INT)))
			->andWhere($qb->expr()->eq('user_id', $qb->createNamedParameter($userId)));
		return $qb->executeStatement() > 0;
	}

	/** @return int number of removed tokens */
	public function deleteForUser(string $userId): int {
		$qb = $this->db->getQueryBuilder();
		$qb->delete(self::TABLE)
			->where($qb->expr()->eq('user_id', $qb->createNamedParameter($userId)));
		return $qb->executeStatement();
	}

	/** @return int number of removed tokens */
	public function deleteAll(): int {
		$qb = $this->db->getQueryBuilder();
		$qb->delete(self::TABLE);
		return $qb->executeStatement();
	}

	/**
	 * Before tokens per device, every user had at most one token, so it uploaded the user's AI tags. Marks the tokens
	 * of these users as having uploaded AI data (at their last use), so that a second PC sees the first one at once.
	 *
	 * @param list<string> $userIds users with AI tags ({@see TagMapper::userIdsWithAiTags()})
	 * @return int number of marked tokens
	 */
	public function markEarlierAiUploads(array $userIds): int {
		$marked = 0;
		foreach ($userIds as $uid) {
			foreach ($this->findForUser($uid) as $row) {
				if ($row['last_ai_upload_at'] === null) {
					$this->markAiUpload($row['id'], $row['last_used_at'] ?? $row['created_at']);
					$marked++;
				}
			}
		}
		return $marked;
	}
}
