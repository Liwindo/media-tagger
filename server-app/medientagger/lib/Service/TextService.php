<?php

declare(strict_types=1);

namespace OCA\Medientagger\Service;

use InvalidArgumentException;
use OCA\Medientagger\Db\TextMapper;
use OCP\AppFramework\Utility\ITimeFactory;
use OCP\Files\File;
use OCP\Files\IRootFolder;

/**
 * Private image texts behind the API (0.4.0). Input arrives as untrusted `mixed` and is validated here; the user id
 * always comes from the authenticated token. Every file id is checked against the user's own folder before writing.
 * DescriptionService does the same for the descriptions (0.6.0), with its own mapper.
 *
 * @psalm-suppress ClassMustBeFinal Not final: mocked in unit tests and extended by DescriptionService.
 */
class TextService {
	public const int MAX_ITEMS = 500;
	/** Name of the request field, for the error messages. */
	protected const string FIELD = 'texts';
	/** Whether each item may name its source ('ai' or 'manual'; missing = 'ai'). The image texts have none. */
	protected const bool SOURCES = false;

	public function __construct(
		private TextMapper $mapper,
		private IRootFolder $rootFolder,
		private ITimeFactory $time,
	) {
	}

	/**
	 * Stores or removes (empty text) the texts of files.
	 *
	 * @return list<array{fileId: int, result: 'stored'|'removed'|'unchanged'|'not_accessible'}>
	 * @throws InvalidArgumentException on malformed input (whole request rejected, nothing written)
	 */
	public function apply(string $userId, mixed $texts): array {
		$parsed = self::parse($texts);
		$userFolder = $this->rootFolder->getUserFolder($userId);
		$now = $this->time->getTime();
		$results = [];
		foreach ($parsed as [$fileId, $text, $textLc, $source]) {
			if (!($userFolder->getFirstNodeById($fileId) instanceof File)) {
				$results[] = ['fileId' => $fileId, 'result' => 'not_accessible'];
				continue;
			}
			$results[] = ['fileId' => $fileId, 'result' => $this->store($userId, $fileId, $text, $textLc, $source, $now)];
		}
		return $results;
	}

	/**
	 * Stores ($text not empty) or removes the text of one accessible file; $source is 'ai' for the image texts.
	 *
	 * @return 'stored'|'removed'|'unchanged'
	 */
	protected function store(string $userId, int $fileId, string $text, string $textLc, string $source, int $now): string {
		if ($text === '') {
			return $this->mapper->remove($userId, $fileId) > 0 ? 'removed' : 'unchanged';
		}
		return $this->mapper->set($userId, $fileId, $text, $textLc, $now) ? 'stored' : 'unchanged';
	}

	/** @return list<array{0: int, 1: string, 2: string, 3: string}> [fileId, text, search form, source] */
	private static function parse(mixed $texts): array {
		if (!is_array($texts) || !array_is_list($texts) || $texts === [] || count($texts) > self::MAX_ITEMS) {
			throw new InvalidArgumentException(static::FIELD . ' must be a non-empty list of at most ' . self::MAX_ITEMS . ' items');
		}
		$out = [];
		$seen = [];
		foreach ($texts as $t) {
			if (!is_array($t) || !isset($t['fileId']) || !is_int($t['fileId']) || $t['fileId'] <= 0
				|| !array_key_exists('text', $t) || !is_string($t['text'])) {
				throw new InvalidArgumentException('each item needs a positive integer fileId and a string text');
			}
			if (isset($seen[$t['fileId']])) {
				throw new InvalidArgumentException('a fileId may appear only once');
			}
			$seen[$t['fileId']] = true;
			$source = 'ai';
			if (static::SOURCES && array_key_exists('source', $t)) {
				if (!is_string($t['source']) || !in_array($t['source'], ['ai', 'manual'], true)) {
					throw new InvalidArgumentException("source must be 'ai' or 'manual'");
				}
				$source = $t['source'];
			}
			[$text, $textLc] = TextValidator::normalize($t['text']);
			$out[] = [$t['fileId'], $text, $textLc, $source];
		}
		return $out;
	}
}
