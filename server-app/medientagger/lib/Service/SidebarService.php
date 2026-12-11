<?php

declare(strict_types=1);

namespace OCA\Medientagger\Service;

use InvalidArgumentException;
use OCA\Medientagger\Db\DescriptionMapper;
use OCA\Medientagger\Db\TagMapper;
use OCA\Medientagger\Db\TextMapper;
use OCP\Files\File;
use OCP\Files\IRootFolder;

/**
 * The "Media Tagger" tab in the Files sidebar: tags, description and image text of ONE file of the signed-in user,
 * adding and removing tags. Every tag can be removed there (AI tags too - the user acts himself), added
 * tags are manual tags, description and image text are read-only. All changes go through TagService (same validation and per-file
 * access check as the API); the file must be a file the user can access in his own folder.
 *
 * @psalm-suppress ClassMustBeFinal Not final: mocked in unit tests.
 */
class SidebarService {
	public function __construct(
		private TagService $tags,
		private TextMapper $texts,
		private DescriptionMapper $descriptions,
		private IRootFolder $rootFolder,
	) {
	}

	/**
	 * @return array{tags: list<array{tag: string, source: string}>, description: ?string, text: ?string}|null null: no such file for the user
	 */
	public function info(string $userId, int $fileId): ?array {
		if ($fileId <= 0 || !($this->rootFolder->getUserFolder($userId)->getFirstNodeById($fileId) instanceof File)) {
			return null;
		}
		$tags = $this->tags->query($userId, [$fileId])[$fileId] ?? [];
		usort($tags, static fn (array $a, array $b): int => strnatcasecmp($a['tag'], $b['tag']));
		$description = $this->descriptions->getTextsForFiles($userId, [$fileId])[$fileId] ?? null;
		$text = $this->texts->getTextsForFiles($userId, [$fileId])[$fileId] ?? null;
		return ['tags' => $tags, 'description' => $description, 'text' => $text];
	}

	/**
	 * Adds the tag as a manual tag (an AI tag of the same name becomes the user's).
	 *
	 * @return array{tags: list<array{tag: string, source: string}>, description: ?string, text: ?string}|null null: no such file for the user
	 * @throws InvalidArgumentException tag not allowed
	 */
	public function add(string $userId, int $fileId, mixed $tag): ?array {
		return $this->change($userId, $fileId, 'add', $tag);
	}

	/**
	 * Removes the tag, whatever its source.
	 *
	 * @return array{tags: list<array{tag: string, source: string}>, description: ?string, text: ?string}|null null: no such file for the user
	 * @throws InvalidArgumentException tag not allowed
	 */
	public function remove(string $userId, int $fileId, mixed $tag): ?array {
		return $this->change($userId, $fileId, 'remove', $tag);
	}

	/** @return array{tags: list<array{tag: string, source: string}>, description: ?string, text: ?string}|null */
	private function change(string $userId, int $fileId, string $field, mixed $tag): ?array {
		if (!is_string($tag)) {
			throw new InvalidArgumentException('Invalid tag');
		}
		if ($fileId <= 0) {
			return null;
		}
		// source "manual": the user's own action - adds manual tags and removes tags of any source (TagService rules)
		$result = $this->tags->apply($userId, [['fileId' => $fileId, $field => [$tag]]], TagMapper::SOURCE_MANUAL);
		if (isset($result[0]['error'])) {
			return null;
		}
		return $this->info($userId, $fileId);
	}
}
