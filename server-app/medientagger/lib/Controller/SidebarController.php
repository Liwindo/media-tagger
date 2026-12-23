<?php

declare(strict_types=1);

namespace OCA\Medientagger\Controller;

use InvalidArgumentException;
use OCA\Medientagger\AppInfo\Application;
use OCA\Medientagger\Service\SidebarService;
use OCP\AppFramework\Http;
use OCP\AppFramework\Http\Attribute\ApiRoute;
use OCP\AppFramework\Http\Attribute\NoAdminRequired;
use OCP\AppFramework\Http\Attribute\UserRateLimit;
use OCP\AppFramework\Http\DataResponse;
use OCP\AppFramework\OCSController;
use OCP\IRequest;
use OCP\IUserSession;

/**
 * The "Media Tagger" tab in the Files sidebar: OCS routes /ocs/v2.php/apps/medientagger/sidebar...
 *
 * SECURITY: Nextcloud session only (no #[PublicPage]), CSRF protected (no #[NoCSRFRequired]), user id from the session.
 * The file id is untrusted: only positive integers, and SidebarService answers only for files in the user's own folder
 * (404 otherwise - also for files that exist but belong to someone else). Tags are validated by TagService (400).
 * Answers contain only the file's tags (+ source), its description and its image text.
 */
final class SidebarController extends OCSController {
	public function __construct(
		IRequest $request,
		private SidebarService $sidebar,
		private IUserSession $userSession,
	) {
		parent::__construct(Application::APP_ID, $request);
	}

	/** @return DataResponse<Http::STATUS_*, array, array<string, mixed>> */
	#[NoAdminRequired]
	#[UserRateLimit(limit: 300, period: 60)]
	#[ApiRoute(verb: 'GET', url: '/sidebar')]
	public function file(mixed $fileId = null): DataResponse {
		$uid = $this->uid();
		$id = self::fileId($fileId);
		if ($uid === null) {
			return new DataResponse([], Http::STATUS_UNAUTHORIZED);
		}
		return self::answer($id === null ? null : $this->sidebar->info($uid, $id));
	}

	/** @return DataResponse<Http::STATUS_*, array, array<string, mixed>> */
	#[NoAdminRequired]
	#[UserRateLimit(limit: 120, period: 60)]
	#[ApiRoute(verb: 'POST', url: '/sidebar/tags/add')]
	public function addTag(mixed $fileId = null, mixed $tag = null): DataResponse {
		return $this->change('add', $fileId, $tag);
	}

	/** @return DataResponse<Http::STATUS_*, array, array<string, mixed>> */
	#[NoAdminRequired]
	#[UserRateLimit(limit: 120, period: 60)]
	#[ApiRoute(verb: 'POST', url: '/sidebar/tags/remove')]
	public function removeTag(mixed $fileId = null, mixed $tag = null): DataResponse {
		return $this->change('remove', $fileId, $tag);
	}

	/** @return DataResponse<Http::STATUS_*, array, array<string, mixed>> */
	private function change(string $what, mixed $fileId, mixed $tag): DataResponse {
		$uid = $this->uid();
		if ($uid === null) {
			return new DataResponse([], Http::STATUS_UNAUTHORIZED);
		}
		$id = self::fileId($fileId);
		if ($id === null) {
			return self::answer(null);
		}
		try {
			return self::answer($what === 'add' ? $this->sidebar->add($uid, $id, $tag) : $this->sidebar->remove($uid, $id, $tag));
		} catch (InvalidArgumentException) {
			return new DataResponse(['error' => 'invalid_tag'], Http::STATUS_BAD_REQUEST);
		}
	}

	/** A positive integer file id (JSON number or the digits of a query parameter), else null. */
	private static function fileId(mixed $value): ?int {
		if (is_int($value)) {
			return $value > 0 ? $value : null;
		}
		if (is_string($value) && preg_match('/^[1-9][0-9]{0,17}$/', $value) === 1) {
			return (int)$value;
		}
		return null;
	}

	private function uid(): ?string {
		return $this->userSession->getUser()?->getUID();
	}

	/**
	 * @param array{tags: list<array{tag: string, source: string}>, description: ?string, text: ?string}|null $info
	 * @return DataResponse<Http::STATUS_*, array, array<string, mixed>>
	 */
	private static function answer(?array $info): DataResponse {
		return $info === null ? new DataResponse([], Http::STATUS_NOT_FOUND) : new DataResponse($info);
	}
}
