<?php

declare(strict_types=1);

namespace OCA\Medientagger\Service;

use InvalidArgumentException;

/**
 * Validation and normalization of the text the desktop app read in an image (meme captions, greetings).
 * Pure functions, no I/O.
 *
 * The text is machine-read and messy, so it is repaired (tabs, stray control characters, runs of spaces) rather than
 * rejected - except invalid UTF-8 and over-long input, which reject the whole request (the desktop app never sends
 * either). The search form is lowercase words separated by single spaces, with a space at both ends, so a word-prefix
 * search is a plain LIKE '% term%' on every database.
 */
final class TextValidator {
	/** Characters (not bytes) after normalization; the desktop app reads at most a few hundred per image. */
	public const int MAX_LENGTH = 2000;

	/**
	 * @return array{0: string, 1: string} [display text, search form]; both '' for an empty text (= remove it)
	 * @throws InvalidArgumentException on invalid UTF-8 or a text longer than MAX_LENGTH
	 */
	public static function normalize(string $text): array {
		if (preg_match('//u', $text) !== 1) {
			throw new InvalidArgumentException('Invalid text');
		}
		$text = self::nfc($text);
		$text = str_replace(["\r\n", "\r", "\t"], ["\n", "\n", ' '], $text);
		$text = (string)preg_replace('/[^\P{Cc}\n]/u', '', $text);   // control characters except the line break
		$lines = [];
		foreach (explode("\n", $text) as $line) {
			$line = trim((string)preg_replace('/[ \x{00A0}]{2,}/u', ' ', $line));
			if ($line !== '') {
				$lines[] = $line;
			}
		}
		$text = implode("\n", $lines);
		if (mb_strlen($text) > self::MAX_LENGTH) {
			throw new InvalidArgumentException('Text too long');
		}
		if ($text === '') {
			return ['', ''];
		}
		return [$text, self::searchForm($text)];
	}

	/** Lowercase words (letters and digits) separated by single spaces, padded with one space on both ends. */
	public static function searchForm(string $text): string {
		$words = preg_split('/[^\p{L}\p{N}]+/u', mb_strtolower(self::nfc($text)), -1, PREG_SPLIT_NO_EMPTY);
		return $words === false || $words === [] ? '' : ' ' . implode(' ', $words) . ' ';
	}

	/**
	 * A short excerpt of the text around the first word starting with one of the terms, for the search results.
	 * Null if no word of the text starts with a term.
	 *
	 * @param list<string> $termsLc lowercase search terms
	 */
	public static function excerpt(string $text, array $termsLc, int $width = 60): ?string {
		$flat = (string)preg_replace('/\s+/u', ' ', $text);
		$best = null;
		foreach ($termsLc as $term) {
			if (preg_match('/(?<![\p{L}\p{N}])' . preg_quote($term, '/') . '/iu', $flat, $m, PREG_OFFSET_CAPTURE) === 1) {
				$pos = mb_strlen(substr($flat, 0, $m[0][1]));   // byte offset -> character offset
				$best = $best === null ? $pos : min($best, $pos);
			}
		}
		if ($best === null) {
			return null;
		}
		// Some context before the match, cut at word boundaries where possible.
		$len = mb_strlen($flat);
		$start = max(0, $best - intdiv($width, 3));
		if ($start > 0) {
			$space = mb_strpos($flat, ' ', $start);
			if ($space !== false && $space < $best) {
				$start = $space + 1;
			}
		}
		$end = min($len, $start + $width);
		if ($end < $len) {
			$space = mb_strrpos(mb_substr($flat, 0, $end + 1), ' ');
			if ($space !== false && $space > $best) {
				$end = $space;
			}
		}
		return ($start > 0 ? '…' : '') . trim(mb_substr($flat, $start, $end - $start)) . ($end < $len ? '…' : '');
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
