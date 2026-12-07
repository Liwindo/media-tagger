<?php

declare(strict_types=1);

namespace OCA\Medientagger\Service;

/**
 * The user already has {@see TokenService::MAX_TOKENS} tokens; one has to be revoked before another is created.
 */
final class TooManyTokensException extends \RuntimeException {
	public function __construct() {
		parent::__construct('too many tokens');
	}
}
