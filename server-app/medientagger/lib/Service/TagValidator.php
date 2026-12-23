<?php

declare(strict_types=1);

namespace OCA\Medientagger\Service;

use InvalidArgumentException;

/**
 * Validation and normalization of tags and search terms. Pure functions, no I/O.
 */
final class TagValidator {
	public const int MAX_LENGTH = 64;
	public const int MAX_SEARCH_TERMS = 5;
	public const int MIN_TERM_LENGTH = 2;

	/** Letters/digits, inner spaces and hyphens; must start and end with a letter or digit. */
	private const string TAG_PATTERN = '/^[\p{L}\p{N}](?:[\p{L}\p{N} \-]*[\p{L}\p{N}])?$/u';

	/**
	 * Normalizes a tag for storage. Throws on anything not matching the allowed format.
	 *
	 * @return array{0: string, 1: string} [display form, lowercase form]
	 */
	public static function normalizeTag(string $tag): array {
		// Reject (not repair) control characters such as NUL, tab, newline, and invalid UTF-8.
		if (preg_match('/\p{Cc}/u', $tag) !== 0) {
			throw new InvalidArgumentException('Invalid tag');
		}
		$tag = self::nfc(trim($tag, ' '));
		$tag = (string)preg_replace('/ {2,}/', ' ', $tag);
		if ($tag === '' || mb_strlen($tag) > self::MAX_LENGTH || preg_match(self::TAG_PATTERN, $tag) !== 1) {
			throw new InvalidArgumentException('Invalid tag');
		}
		return [$tag, mb_strtolower($tag)];
	}

	/**
	 * Splits a free-text search query into lowercase terms. Invalid/short parts are dropped.
	 *
	 * @return list<string>
	 */
	public static function searchTerms(string $query): array {
		$query = self::nfc($query);
		$parts = preg_split('/\s+/u', trim($query), -1, PREG_SPLIT_NO_EMPTY);
		if ($parts === false) {
			return [];
		}
		$terms = [];
		foreach ($parts as $part) {
			$part = mb_strtolower($part);
			if (mb_strlen($part) < self::MIN_TERM_LENGTH || mb_strlen($part) > self::MAX_LENGTH) {
				continue;
			}
			if (preg_match('/^[\p{L}\p{N}\-]+$/u', $part) !== 1) {
				continue;
			}
			// a list, not array keys: PHP would turn a numeric key such as "2024" into an int
			if (in_array($part, $terms, true)) {
				continue;
			}
			$terms[] = $part;
			if (count($terms) >= self::MAX_SEARCH_TERMS) {
				break;
			}
		}
		return $terms;
	}

	private static function nfc(string $s): string {
		if (class_exists(\Normalizer::class)) {
			$n = \Normalizer::normalize($s, \Normalizer::FORM_C);
			if (is_string($n)) {
				return $n;
			}
		}
		return $s;
	}
}
