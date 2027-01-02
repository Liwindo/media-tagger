<?php

declare(strict_types=1);

namespace OCA\Medientagger\Service;

use InvalidArgumentException;
use OCA\Medientagger\Db\DescriptionMapper;
use OCA\Medientagger\Db\TagMapper;
use OCA\Medientagger\Db\TextMapper;
use OCP\IDateTimeFormatter;
use OCP\IL10N;

/**
 * What the personal settings page shows and does for the signed-in user: the tokens (one per PC) with their names and
 * times, creating, renaming and revoking a token, and removing all AI data. The user id always comes from the session
 * (the controller), never from the request.
 *
 * SECURITY: a token is shown only once, in the answer to creating it - afterwards no interface displays or extracts
 * it. The status contains only names and times; only {@see createToken()} returns a plain token, once. The hash is
 * never read here.
 *
 * @psalm-type Device = array{id: int, name: string, named: bool, details: string, ai: string}
 * @psalm-suppress ClassMustBeFinal Not final: mocked in unit tests.
 */
class AccountService {
	public function __construct(
		private TokenService $tokens,
		private TagMapper $tags,
		private TextMapper $texts,
		private DescriptionMapper $descriptions,
		private IDateTimeFormatter $dates,
		private IL10N $l10n,
	) {
	}

	/**
	 * Localized status for the page.
	 *
	 * @return array{hasToken: bool, tokenStatus: string, devices: list<Device>, hasAiData: bool, aiDataStatus: string}
	 */
	public function status(string $userId): array {
		$devices = [];
		foreach ($this->tokens->devices($userId) as $d) {
			$devices[] = [
				'id' => $d['id'],
				'name' => $d['name'] ?? $this->l10n->t('PC without a name'),
				'named' => $d['name'] !== null,
				'details' => $d['last_used_at'] === null
					? $this->l10n->t('Token created on %s, not used yet.', [$this->date($d['created_at'])])
					: $this->l10n->t('Token created on %1$s, last used on %2$s.', [$this->date($d['created_at']), $this->date($d['last_used_at'])]),
				'ai' => $d['last_ai_upload_at'] === null
					? ''
					: $this->l10n->t('AI tags last uploaded on %s.', [$this->date($d['last_ai_upload_at'])]),
			];
		}
		$aiTags = $this->tags->countForUser($userId, TagMapper::SOURCE_AI);
		$descriptions = $this->descriptions->countAiForUser($userId);
		$texts = $this->texts->countForUser($userId);
		$hasAiData = $aiTags + $descriptions + $texts > 0;
		return [
			'hasToken' => $devices !== [],
			'tokenStatus' => $devices === [] ? $this->l10n->t('No PC is connected to your account yet.') : '',
			'devices' => $devices,
			'hasAiData' => $hasAiData,
			'aiDataStatus' => $hasAiData
				? $this->l10n->t('Stored on the server: %1$s, %2$s and %3$s.',
					[$this->aiTags($aiTags), $this->descriptionCount($descriptions), $this->imageTexts($texts)])
				: $this->l10n->t('No AI data on the server.'),
		];
	}

	/** Why a session signed in with an app password changes nothing on the page, and what the user can do. */
	public function appPasswordRefused(): string {
		return $this->l10n->t('This session is signed in with an app password. To change tokens or AI data, sign in to Nextcloud with your password instead.');
	}

	/**
	 * A new token for another PC (the other tokens stay valid). The ONLY place the plain token leaves the server app.
	 *
	 * @throws TooManyTokensException
	 */
	public function createToken(string $userId): string {
		return $this->tokens->create($userId);
	}

	public function tooManyTokens(): string {
		return $this->l10n->t('At most %s tokens – first revoke one you no longer need.', [(string)TokenService::MAX_TOKENS]);
	}

	public function revokeToken(string $userId, int $tokenId): bool {
		return $this->tokens->revoke($userId, $tokenId);
	}

	/**
	 * Gives one of the user's tokens another name.
	 *
	 * @throws InvalidArgumentException when the name is not valid (see {@see invalidName()} for the text)
	 */
	public function renameToken(string $userId, int $tokenId, mixed $name): bool {
		return $this->tokens->rename($userId, $tokenId, $name);
	}

	public function invalidName(): string {
		return $this->l10n->t('The name must be 1 to %s characters long.', [(string)TokenService::MAX_NAME]);
	}

	/**
	 * Removes the user's AI tags, descriptions and image texts; manual tags and own descriptions stay (the user's own
	 * work).
	 *
	 * @return array{tags: int, descriptions: int, texts: int, message: string}
	 */
	public function removeAiData(string $userId): array {
		$tags = $this->tags->deleteAiForUser($userId);
		$descriptions = $this->descriptions->deleteAiForUser($userId);
		$texts = $this->texts->deleteAllForUser($userId);
		return [
			'tags' => $tags,
			'descriptions' => $descriptions,
			'texts' => $texts,
			'message' => $this->l10n->t('Removed: %1$s, %2$s and %3$s.',
				[$this->aiTags($tags), $this->descriptionCount($descriptions), $this->imageTexts($texts)]),
		];
	}

	private function date(int $timestamp): string {
		return $this->dates->formatDateTime($timestamp, 'long', 'short');
	}

	private function aiTags(int $n): string {
		return $this->grouped($this->l10n->n('%n AI tag', '%n AI tags', $n), $n);
	}

	private function descriptionCount(int $n): string {
		return $this->grouped($this->l10n->n('%n description', '%n descriptions', $n), $n);
	}

	private function imageTexts(int $n): string {
		return $this->grouped($this->l10n->n('%n text from an image', '%n texts from images', $n), $n);
	}

	/**
	 * The count in a plural text with digits grouped like the user's locale ("1,240", "1.240"). Nextcloud picks the plural
	 * form by %n and writes the plain number there, so the grouped number replaces it afterwards (the texts hold no
	 * other digits).
	 */
	private function grouped(string $text, int $n): string {
		if ($n < 1000) {
			return $text;
		}
		$locale = $this->l10n->getLocaleCode();
		$digits = self::groupDigits($n, $locale !== '' ? $locale : $this->l10n->getLanguageCode(), extension_loaded('intl'));
		return (string)preg_replace_callback('/(?<!\d)' . $n . '(?!\d)/', static fn (): string => $digits, $text, 1);
	}

	/** $n with grouped digits for a locale; without PHP's intl extension right for German and English only. */
	public static function groupDigits(int $n, string $locale, bool $intl): string {
		if ($intl) {
			$formatted = (new \NumberFormatter($locale, \NumberFormatter::DECIMAL))->format($n);
			if (is_string($formatted)) {
				return $formatted;
			}
		}
		return number_format($n, 0, '', str_starts_with(strtolower($locale), 'de') ? '.' : ',');
	}
}
