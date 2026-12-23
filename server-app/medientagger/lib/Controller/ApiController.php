<?php

declare(strict_types=1);

namespace OCA\Medientagger\Controller;

use InvalidArgumentException;
use OCA\Medientagger\AppInfo\Application;
use OCA\Medientagger\Service\DescriptionService;
use OCA\Medientagger\Service\TagService;
use OCA\Medientagger\Service\TextService;
use OCA\Medientagger\Service\TokenOwner;
use OCA\Medientagger\Service\TokenService;
use OCP\App\IAppManager;
use OCP\AppFramework\Http;
use OCP\AppFramework\Http\Attribute\AnonRateLimit;
use OCP\AppFramework\Http\Attribute\ApiRoute;
use OCP\AppFramework\Http\Attribute\BruteForceProtection;
use OCP\AppFramework\Http\Attribute\NoCSRFRequired;
use OCP\AppFramework\Http\Attribute\PublicPage;
use OCP\AppFramework\Http\DataResponse;
use OCP\AppFramework\OCSController;
use OCP\Config\IUserConfig;
use OCP\IConfig;
use OCP\IRequest;
use Psr\Log\LoggerInterface;

/**
 * Narrow token-authenticated API for the local tagger.
 *
 * Endpoints are #[PublicPage] because they authenticate with the app's own token
 * (header X-Medientagger-Token), NOT with a Nextcloud session or app password. A
 * Nextcloud session is ignored entirely. Failed authentications are throttled by
 * Nextcloud's brute-force protection and logged as "Login failed" (fail2ban); all calls are rate limited per IP.
 *
 * Every token belongs to one device (PC). whoami names this device and the user's other devices with their last
 * upload of AI data: two PCs analysing the same account would remove each other's AI tags, so the desktop app warns.
 *
 * Base URL: /ocs/v2.php/apps/medientagger/api/v1/...
 */
final class ApiController extends OCSController {
	public const string TOKEN_HEADER = 'X-Medientagger-Token';
	private const string BF_ACTION = 'medientagger_token';

	/** What this server version offers beyond 0.3 - the desktop app checks this instead of comparing version numbers. */
	public const array FEATURES = ['texts', 'devices', 'descriptions', 'descriptionSources'];

	/** The token of this request (set by authenticate()). */
	private ?TokenOwner $owner = null;

	public function __construct(
		IRequest $request,
		private TokenService $tokens,
		private TagService $tags,
		private TextService $texts,
		private DescriptionService $descriptions,
		private IAppManager $appManager,
		private IUserConfig $userConfig,
		private IConfig $config,
		private LoggerInterface $logger,
	) {
		parent::__construct(Application::APP_ID, $request);
	}

	/** @return DataResponse<Http::STATUS_*, array, array<string, mixed>> */
	#[PublicPage]
	#[NoCSRFRequired]
	#[BruteForceProtection(action: self::BF_ACTION)]
	#[AnonRateLimit(limit: 120, period: 60)]
	#[ApiRoute(verb: 'GET', url: '/api/v1/whoami')]
	public function whoami(): DataResponse {
		$uid = $this->authenticate();
		if ($uid === null) {
			return $this->unauthorized();
		}
		$device = null;
		$others = [];
		foreach ($this->tokens->devices($uid) as $d) {
			if ($d['id'] === $this->owner?->tokenId) {
				$device = ['id' => $d['id'], 'name' => $d['name']];
			} else {
				$others[] = ['id' => $d['id'], 'name' => $d['name'], 'lastAiUpload' => $d['last_ai_upload_at']];
			}
		}
		return new DataResponse([
			'user' => $uid,
			'appVersion' => $this->appManager->getAppVersion(Application::APP_ID),
			'language' => $this->accountLanguage($uid),
			'features' => self::FEATURES,
			'device' => $device,
			'otherDevices' => $others,
		]);
	}

	/**
	 * Names the device of this token while it has no name (the desktop app sends its PC name when the token is saved;
	 * a name the user gave in the settings stays). Answers the name the device has afterwards.
	 * @return DataResponse<Http::STATUS_*, array, array<string, mixed>>
	 */
	#[PublicPage]
	#[NoCSRFRequired]
	#[BruteForceProtection(action: self::BF_ACTION)]
	#[AnonRateLimit(limit: 60, period: 60)]
	#[ApiRoute(verb: 'POST', url: '/api/v1/device')]
	public function nameDevice(mixed $name = null): DataResponse {
		$uid = $this->authenticate();
		$owner = $this->owner;
		if ($uid === null || $owner === null) {
			return $this->unauthorized();
		}
		try {
			$this->tokens->nameIfUnnamed($owner->tokenId, $name);
		} catch (InvalidArgumentException $e) {
			return new DataResponse(['message' => $e->getMessage()], Http::STATUS_BAD_REQUEST);
		}
		$current = null;
		foreach ($this->tokens->devices($uid) as $d) {
			if ($d['id'] === $owner->tokenId) {
				$current = $d['name'];
			}
		}
		return new DataResponse(['name' => $current]);
	}

	/** @return DataResponse<Http::STATUS_*, array, array<string, mixed>> */
	#[PublicPage]
	#[NoCSRFRequired]
	#[BruteForceProtection(action: self::BF_ACTION)]
	#[AnonRateLimit(limit: 600, period: 60)]
	#[ApiRoute(verb: 'POST', url: '/api/v1/resolve')]
	public function resolve(mixed $paths = null): DataResponse {
		$uid = $this->authenticate();
		if ($uid === null) {
			return $this->unauthorized();
		}
		try {
			return new DataResponse(['files' => $this->tags->resolve($uid, $paths)]);
		} catch (InvalidArgumentException $e) {
			return new DataResponse(['message' => $e->getMessage()], Http::STATUS_BAD_REQUEST);
		}
	}

	/** @return DataResponse<Http::STATUS_*, array, array<string, mixed>> */
	#[PublicPage]
	#[NoCSRFRequired]
	#[BruteForceProtection(action: self::BF_ACTION)]
	#[AnonRateLimit(limit: 600, period: 60)]
	#[ApiRoute(verb: 'POST', url: '/api/v1/tags/query')]
	public function queryTags(mixed $fileIds = null): DataResponse {
		$uid = $this->authenticate();
		if ($uid === null) {
			return $this->unauthorized();
		}
		try {
			// Object with string keys so JSON stays a map even for sequential ids.
			$tags = [];
			foreach ($this->tags->query($uid, $fileIds) as $id => $list) {
				$tags[(string)$id] = $list;
			}
			return new DataResponse(['tags' => (object)$tags]);
		} catch (InvalidArgumentException $e) {
			return new DataResponse(['message' => $e->getMessage()], Http::STATUS_BAD_REQUEST);
		}
	}

	/** @return DataResponse<Http::STATUS_*, array, array<string, mixed>> */
	#[PublicPage]
	#[NoCSRFRequired]
	#[BruteForceProtection(action: self::BF_ACTION)]
	#[AnonRateLimit(limit: 600, period: 60)]
	#[ApiRoute(verb: 'POST', url: '/api/v1/tags/apply')]
	public function applyTags(mixed $changes = null, mixed $source = null): DataResponse {
		$uid = $this->authenticate();
		if ($uid === null) {
			return $this->unauthorized();
		}
		try {
			$results = $this->tags->apply($uid, $changes, $source);
			if ($source === 'ai' && self::addsSomething($changes)) {
				$this->noteAiUpload();
			}
			return new DataResponse(['results' => $results]);
		} catch (InvalidArgumentException $e) {
			return new DataResponse(['message' => $e->getMessage()], Http::STATUS_BAD_REQUEST);
		}
	}

	/**
	 * Stores or removes (empty text) the text the desktop app read in images: texts = [{fileId, text}, ...].
	 * @return DataResponse<Http::STATUS_*, array, array<string, mixed>>
	 */
	#[PublicPage]
	#[NoCSRFRequired]
	#[BruteForceProtection(action: self::BF_ACTION)]
	#[AnonRateLimit(limit: 600, period: 60)]
	#[ApiRoute(verb: 'POST', url: '/api/v1/texts/apply')]
	public function applyTexts(mixed $texts = null): DataResponse {
		$uid = $this->authenticate();
		if ($uid === null) {
			return $this->unauthorized();
		}
		try {
			$results = $this->texts->apply($uid, $texts);
			if (self::storesText($texts)) {
				$this->noteAiUpload();
			}
			return new DataResponse(['results' => $results]);
		} catch (InvalidArgumentException $e) {
			return new DataResponse(['message' => $e->getMessage()], Http::STATUS_BAD_REQUEST);
		}
	}

	/**
	 * Stores or removes (empty text) the descriptions the desktop app wrote about images - one sentence per file:
	 * descriptions = [{fileId, text, source?}, ...]. Same rules as texts/apply; source 'ai' (default) or 'manual' (the
	 * user's own sentence, never replaced or removed by an 'ai' one - DescriptionService).
	 * @return DataResponse<Http::STATUS_*, array, array<string, mixed>>
	 */
	#[PublicPage]
	#[NoCSRFRequired]
	#[BruteForceProtection(action: self::BF_ACTION)]
	#[AnonRateLimit(limit: 600, period: 60)]
	#[ApiRoute(verb: 'POST', url: '/api/v1/descriptions/apply')]
	public function applyDescriptions(mixed $descriptions = null): DataResponse {
		$uid = $this->authenticate();
		if ($uid === null) {
			return $this->unauthorized();
		}
		try {
			$results = $this->descriptions->apply($uid, $descriptions);
			if (self::storesText($descriptions, aiOnly: true)) {
				$this->noteAiUpload();
			}
			return new DataResponse(['results' => $results]);
		} catch (InvalidArgumentException $e) {
			return new DataResponse(['message' => $e->getMessage()], Http::STATUS_BAD_REQUEST);
		}
	}

	/**
	 * The language the user chose in Nextcloud (e.g. "de" = informal German, "de_DE" = formal), or null when none is
	 * chosen - then Nextcloud follows the browser and the desktop app follows Windows. An admin's force_language wins,
	 * as in Nextcloud. Only well-formed codes are passed on.
	 */
	private function accountLanguage(string $uid): ?string {
		$forced = $this->config->getSystemValue('force_language', false);
		$lang = is_string($forced) && $forced !== '' ? $forced : $this->userConfig->getValueString($uid, 'core', 'lang', '');
		return preg_match('/^[a-z]{2,3}(_[A-Za-z0-9]{2,8})?$/', $lang) === 1 ? $lang : null;
	}

	private function authenticate(): ?string {
		$token = $this->request->getHeader(self::TOKEN_HEADER);
		$this->owner = $token === '' ? null : $this->tokens->authenticate($token);
		return $this->owner?->userId;
	}

	/** The device of this request uploaded AI data (what makes it an "analysing" PC for the others). */
	private function noteAiUpload(): void {
		if ($this->owner !== null) {
			$this->tokens->noteAiUpload($this->owner->tokenId);
		}
	}

	/** At least one change adds a tag (removing alone, e.g. "remove all AI tags", does not make a PC an analysing one). */
	private static function addsSomething(mixed $changes): bool {
		if (!is_array($changes)) {
			return false;
		}
		foreach ($changes as $c) {
			if (is_array($c) && is_array($c['add'] ?? null) && $c['add'] !== []) {
				return true;
			}
		}
		return false;
	}

	/**
	 * At least one image text or description is stored (an empty text removes one). $aiOnly: only sentences of the
	 * models count - the user's own sentence does not make a PC an analysing one.
	 */
	private static function storesText(mixed $texts, bool $aiOnly = false): bool {
		if (!is_array($texts)) {
			return false;
		}
		foreach ($texts as $t) {
			if (is_array($t) && is_string($t['text'] ?? null) && trim($t['text']) !== ''
				&& !($aiOnly && ($t['source'] ?? 'ai') !== 'ai')) {
				return true;
			}
		}
		return false;
	}

	/**
	 * A missing, unknown or revoked token: counts as a failed attempt for the client's IP in Nextcloud's brute-force
	 * protection (delays, then a block), and is logged as a warning like a failed Nextcloud login - "Login failed: ..."
	 * is what the fail2ban filter of Nextcloud's admin manual looks for, and every log entry carries the client's
	 * address (remoteAddr). Neither the token nor any part of it is logged.
	 * @return DataResponse<Http::STATUS_*, array, array<string, mixed>>
	 */
	private function unauthorized(): DataResponse {
		$this->logger->warning('Login failed: Media Tagger token missing, unknown or revoked', ['app' => Application::APP_ID]);
		$response = new DataResponse(['message' => 'Unauthorized'], Http::STATUS_UNAUTHORIZED);
		$response->throttle(['action' => self::BF_ACTION]);
		return $response;
	}
}
