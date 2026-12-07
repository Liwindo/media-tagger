<?php

declare(strict_types=1);

namespace OCA\Medientagger\Service;

use InvalidArgumentException;
use OCA\Medientagger\Db\TokenMapper;
use OCP\AppFramework\Utility\ITimeFactory;
use OCP\IUserManager;

/**
 * API tokens: creation, verification, naming, revocation. A user has one token per device (PC), each revocable on
 * its own.
 *
 * Format: "medientagger_" + 43 chars base64url (32 random bytes = 256 bit).
 * Only SHA-256(token) is stored. A fast hash is adequate because the token has
 * full 256-bit entropy (no dictionary to attack), and it allows an indexed lookup.
 *
 * @psalm-import-type DeviceRow from TokenMapper
 * @psalm-suppress ClassMustBeFinal Not final: mocked in unit tests.
 */
class TokenService {
	public const string PREFIX = 'medientagger_';
	/** Tokens per user - plenty for one per PC, and a bound for a script that creates tokens in a loop. */
	public const int MAX_TOKENS = 20;
	public const int MAX_NAME = 64;
	private const string FORMAT = '/^medientagger_[A-Za-z0-9_-]{43}$/';

	public function __construct(
		private TokenMapper $mapper,
		private IUserManager $userManager,
		private ITimeFactory $time,
	) {
	}

	/**
	 * Creates another token for the user (the other ones stay valid). Returns the plain token (show once).
	 *
	 * @throws TooManyTokensException when the user already has {@see MAX_TOKENS}
	 */
	public function create(string $userId): string {
		if ($this->mapper->countForUser($userId) >= self::MAX_TOKENS) {
			throw new TooManyTokensException();
		}
		$token = self::PREFIX . rtrim(strtr(base64_encode(random_bytes(32)), '+/', '-_'), '=');
		$this->mapper->add($userId, self::hash($token), $this->time->getTime());
		return $token;
	}

	/** Revokes one token of the user. */
	public function revoke(string $userId, int $tokenId): bool {
		return $this->mapper->deleteOne($userId, $tokenId);
	}

	/** Revokes every token of the user. @return int how many */
	public function revokeAll(string $userId): int {
		return $this->mapper->deleteForUser($userId);
	}

	/**
	 * Gives one token of the user a name.
	 *
	 * @throws InvalidArgumentException when the name is empty, too long or contains control characters
	 */
	public function rename(string $userId, int $tokenId, mixed $name): bool {
		return $this->mapper->rename($userId, $tokenId, self::validName($name));
	}

	/**
	 * Names the token while it has none (the desktop app sends its PC name; a name the user gave stays).
	 *
	 * @throws InvalidArgumentException when the name is not valid
	 */
	public function nameIfUnnamed(int $tokenId, mixed $name): bool {
		return $this->mapper->nameIfUnnamed($tokenId, self::validName($name));
	}

	/** The device of this token uploaded AI tags or image texts now. */
	public function noteAiUpload(int $tokenId): void {
		$this->mapper->markAiUpload($tokenId, $this->time->getTime());
	}

	/** @return list<DeviceRow> the user's tokens without their hashes, oldest first */
	public function devices(string $userId): array {
		return $this->mapper->findForUser($userId);
	}

	/**
	 * The owner and id of a token, or null if the token is malformed, unknown/revoked, or the user does not exist /
	 * is disabled.
	 */
	public function authenticate(string $token): ?TokenOwner {
		if (preg_match(self::FORMAT, $token) !== 1) {
			return null;
		}
		$hash = self::hash($token);
		$row = $this->mapper->findByHash($hash);
		if ($row === null || !hash_equals($row['token_hash'], $hash)) {
			return null;
		}
		$user = $this->userManager->get($row['user_id']);
		if ($user === null || !$user->isEnabled()) {
			return null;
		}
		$this->mapper->touch($row['id'], $this->time->getTime());
		return new TokenOwner($row['user_id'], $row['id']);
	}

	/**
	 * A device name as stored: trimmed, inner runs of spaces and tabs as one space, 1 to {@see MAX_NAME} characters,
	 * valid UTF-8 without line breaks, control or format characters.
	 *
	 * @throws InvalidArgumentException
	 */
	public static function validName(mixed $name): string {
		if (!is_string($name) || preg_match('//u', $name) !== 1) {
			throw new InvalidArgumentException('name: text expected');
		}
		$clean = trim((string)preg_replace('/\h+/u', ' ', $name), ' ');
		if ($clean === '' || mb_strlen($clean) > self::MAX_NAME) {
			throw new InvalidArgumentException('name: 1 to ' . self::MAX_NAME . ' characters');
		}
		if (preg_match('/[\p{Cc}\p{Cf}\p{Co}\p{Cs}\p{Zl}\p{Zp}]/u', $clean) === 1) {
			throw new InvalidArgumentException('name: no control characters');
		}
		return $clean;
	}

	public static function hash(string $token): string {
		return hash('sha256', $token);
	}
}
