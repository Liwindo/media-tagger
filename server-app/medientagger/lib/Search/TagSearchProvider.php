<?php

declare(strict_types=1);

namespace OCA\Medientagger\Search;

use OCA\Medientagger\Db\DescriptionMapper;
use OCA\Medientagger\Db\TagMapper;
use OCA\Medientagger\Db\TextMapper;
use OCA\Medientagger\Service\TagValidator;
use OCA\Medientagger\Service\TextValidator;
use OCP\Files\File;
use OCP\Files\IMimeTypeDetector;
use OCP\Files\IRootFolder;
use OCP\IL10N;
use OCP\IPreview;
use OCP\IURLGenerator;
use OCP\IUser;
use OCP\Search\IProvider;
use OCP\Search\ISearchQuery;
use OCP\Search\SearchResult;
use OCP\Search\SearchResultEntry;

/**
 * Unified search over the current user's private tags, descriptions and image texts (0.4.0: a term may also start a
 * word of the text the desktop app read in the image; the result then shows the matching part of the text). 0.4.1:
 * several terms stay complete when one of them is on more than MAX_CANDIDATES files (see matchAllTerms). 0.6.0: the
 * same for the description (one sentence about what the image shows); its matching part is shown without quotes.
 *
 * Result entries carry the same 'fileId' and 'path' attributes as the core
 * Files provider, so the Android app opens them as files (verified in the
 * android-library source: SearchResultEntry.isFile / remotePath()).
 *
 * SECURITY:
 *  - only tags of $user are queried (user id comes from the server, not the request)
 *  - every hit is resolved through the user's own folder; files the user can no
 *    longer access (deleted, unshared) are silently skipped
 */
final class TagSearchProvider implements IProvider {
	/** Upper bound of candidate ids per term, protects the DB on broad terms. */
	public const int MAX_CANDIDATES = 5000;
	public const int MAX_PAGE_SIZE = 50;

	public function __construct(
		private TagMapper $mapper,
		private TextMapper $texts,
		private DescriptionMapper $descriptions,
		private IRootFolder $rootFolder,
		private IURLGenerator $urlGenerator,
		private IPreview $previewManager,
		private IMimeTypeDetector $mimeTypeDetector,
		private IL10N $l10n,
	) {
	}

	#[\Override]
	public function getId(): string {
		return 'medientagger';
	}

	#[\Override]
	public function getName(): string {
		// the app's name in the user's language ("Medientagger" in German)
		return $this->l10n->t('Media Tagger');
	}

	#[\Override]
	public function getOrder(string $route, array $routeParameters): ?int {
		// Directly after the core Files provider.
		return 6;
	}

	#[\Override]
	public function search(IUser $user, ISearchQuery $query): SearchResult {
		$name = $this->getName();
		$terms = TagValidator::searchTerms($query->getTerm());
		if ($terms === []) {
			return SearchResult::complete($name, []);
		}

		$uid = $user->getUID();
		// A file matches when EVERY term starts one of its tags or a word of its description or image text.
		$lists = [];
		$capped = [];
		foreach ($terms as $term) {
			$tagIds = $this->mapper->findFileIdsByTagPrefix($uid, $term, self::MAX_CANDIDATES);
			$textIds = $this->texts->findFileIdsByWordPrefix($uid, $term, self::MAX_CANDIDATES);
			$descriptionIds = $this->descriptions->findFileIdsByWordPrefix($uid, $term, self::MAX_CANDIDATES);
			// a full list means: the term is on more files than were returned (the older ones are missing)
			$capped[] = count($tagIds) >= self::MAX_CANDIDATES || count($textIds) >= self::MAX_CANDIDATES
				|| count($descriptionIds) >= self::MAX_CANDIDATES;
			$ids = array_values(array_unique(array_merge($tagIds, $textIds, $descriptionIds)));
			rsort($ids);   // newest id first, as before
			$lists[] = $ids;
		}
		$candidates = in_array(true, $capped, true)
			? $this->matchAllTerms($uid, $terms, $lists, $capped)
			: TagMapper::intersectOrdered($lists);
		$cursor = $query->getCursor();
		$offset = is_numeric($cursor) ? max(0, (int)$cursor) : 0;
		$limit = max(1, min($query->getLimit(), self::MAX_PAGE_SIZE));

		$userFolder = $this->rootFolder->getUserFolder($uid);
		/** @var list<File> $files */
		$files = [];
		$i = $offset;
		$n = count($candidates);
		for (; $i < $n && count($files) < $limit; $i++) {
			$node = $userFolder->getFirstNodeById($candidates[$i]);
			if ($node instanceof File) {
				$files[] = $node;
			}
		}

		$ids = array_map(static fn (File $f): int => $f->getId(), $files);
		$tags = $this->mapper->getTagsForFiles($uid, $ids);
		$texts = $this->texts->getTextsForFiles($uid, $ids);
		$descriptions = $this->descriptions->getTextsForFiles($uid, $ids);
		$entries = [];
		foreach ($files as $file) {
			$id = $file->getId();
			$path = $userFolder->getRelativePath($file->getPath()) ?? '';
			$excerpt = isset($texts[$id]) ? TextValidator::excerpt($texts[$id], $terms) : null;
			$described = isset($descriptions[$id]) ? TextValidator::excerpt($descriptions[$id], $terms) : null;
			$entries[] = $this->toEntry($file, $path, $tags[$id] ?? [], $described, $excerpt);
		}

		return $i < $n
			? SearchResult::paginated($name, $entries, $i)
			: SearchResult::complete($name, $entries);
	}

	/**
	 * AND over several terms when at least one of them hit MAX_CANDIDATES (e.g. an image type that is on nearly every
	 * file): intersecting the capped lists would lose every older file. Instead the shortest complete list is the base
	 * and each capped term is checked against exactly those files in the database; complete lists are intersected in
	 * memory. If every term is capped, the first term is the base - the result is then complete only within its newest
	 * MAX_CANDIDATES files (a deliberate bound on broad queries).
	 *
	 * @param list<string> $terms
	 * @param list<list<int>> $lists ids per term, newest first
	 * @param list<bool> $capped per term: did the database return a full list
	 * @return list<int> newest first
	 */
	private function matchAllTerms(string $uid, array $terms, array $lists, array $capped): array {
		$base = 0;
		foreach ($lists as $i => $ids) {
			if (!$capped[$i] && ($capped[$base] || count($ids) < count($lists[$base]))) {
				$base = $i;
			}
		}
		$result = $lists[$base];
		foreach ($terms as $i => $term) {
			if ($i === $base || $result === []) {
				continue;
			}
			if (!$capped[$i]) {
				$result = TagMapper::intersectOrdered([$result, $lists[$i]]);
				continue;
			}
			$found = array_flip(array_merge(
				$this->mapper->filterFileIdsByTagPrefix($uid, $term, $result),
				$this->texts->filterFileIdsByWordPrefix($uid, $term, $result),
				$this->descriptions->filterFileIdsByWordPrefix($uid, $term, $result)));
			$result = array_values(array_filter($result, static fn (int $id): bool => isset($found[$id])));
		}
		return $result;
	}

	/**
	 * @param list<string> $tags
	 * @param ?string $described part of the description around a search term (null if it did not match)
	 * @param ?string $excerpt part of the image text around a search term (null if the text did not match)
	 */
	private function toEntry(File $file, string $path, array $tags, ?string $described, ?string $excerpt): SearchResultEntry {
		$id = $file->getId();
		$thumbnailUrl = $this->previewManager->isMimeSupported($file->getMimetype())
			? $this->urlGenerator->linkToRouteAbsolute('core.Preview.getPreviewByFileId', ['x' => 32, 'y' => 32, 'fileId' => $id])
			: '';
		$link = $this->urlGenerator->linkToRoute('files.View.showFile', ['fileid' => $id]);

		$subline = implode(', ', $tags);
		if ($described !== null) {
			$subline .= ($subline === '' ? '' : ' · ') . $described;
		}
		if ($excerpt !== null) {
			// quotation marks of the user's language: “…” in English, „…“ in German
			$subline .= ($subline === '' ? '' : ' · ') . $this->l10n->t('“%s”', [$excerpt]);
		}
		// Nextcloud paths always use '/' (dirname() would answer '\' for the root on Windows test machines)
		$slash = strrpos($path, '/');
		$dir = $slash === false ? '' : trim(substr($path, 0, $slash), '/');
		if ($dir !== '') {
			$subline .= ($subline === '' ? '' : ' · ') . $this->l10n->t('in %s', [$dir]);
		}

		$entry = new SearchResultEntry(
			$thumbnailUrl,
			$file->getName(),
			$subline,
			$this->urlGenerator->getAbsoluteURL($link),
			$this->mimeTypeDetector->mimeTypeIcon($file->getMimetype()),
		);
		$entry->addAttribute('fileId', (string)$id);
		$entry->addAttribute('path', $path);
		return $entry;
	}
}
