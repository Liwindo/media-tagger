<?php

declare(strict_types=1);

namespace OCA\Medientagger\Service;

/**
 * An authenticated API token: whose it is and which of the user's tokens (one per device) it is.
 */
final class TokenOwner {
	public function __construct(
		public readonly string $userId,
		public readonly int $tokenId,
	) {
	}
}
