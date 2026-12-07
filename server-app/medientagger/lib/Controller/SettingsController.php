<?php

declare(strict_types=1);

namespace OCA\Medientagger\Controller;

use InvalidArgumentException;
use OCA\Medientagger\AppInfo\Application;
use OCA\Medientagger\Service\AccountService;
use OCA\Medientagger\Service\TooManyTokensException;
use OCP\AppFramework\Http;
use OCP\AppFramework\Http\Attribute\ApiRoute;
use OCP\AppFramework\Http\Attribute\NoAdminRequired;
use OCP\AppFramework\Http\Attribute\PasswordConfirmationRequired;
use OCP\AppFramework\Http\Attribute\UserRateLimit;
use OCP\AppFramework\Http\DataResponse;
use OCP\AppFramework\OCSController;
use OCP\IRequest;
use OCP\IUserSession;

/**
 * The personal settings page: tokens (one per PC) and AI data of the SIGNED-IN user. OCS routes
 * (/ocs/v2.php/apps/medientagger/settings/...), Nextcloud's recommended way for new endpoints.
 *
 * SECURITY:
 *  - Nextcloud session only (no #[PublicPage]) and CSRF protected (no #[NoCSRFRequired]: Nextcloud accepts the request
 *    only with the page's request token or the OCS-APIRequest header, which a foreign site cannot send); the user id
 *    comes from the session, a token id from the URL only ever selects among the signed-in user's own tokens.
 *  - Creating a token and removing the AI data need a recent password confirmation (#[PasswordConfirmationRequired],
 *    like Nextcloud's own app passwords) and are rate limited per user. Revoking does not: it only takes access away.
 *    Renaming changes only a label.
 *  - The plain token is in the answer to createToken() only - once. No route returns it or its hash afterwards
 *    (see AccountService and TokenSecrecyTest); answers are not cached.
 */
final class SettingsController extends OCSController {
	public const string NO_CACHE = 'no-cache, no-store, must-revalidate';

	public function __construct(
		IRequest $request,
		private AccountService $account,
		private IUserSession $userSession,
	) {
		parent::__construct(Application::APP_ID, $request);
	}

	#[NoAdminRequired]
	#[PasswordConfirmationRequired]
	#[UserRateLimit(limit: 5, period: 300)]
	#[ApiRoute(verb: 'POST', url: '/settings/token')]
	public function createToken(): DataResponse {
		$uid = $this->uid();
		if ($uid === null) {
			return self::notSignedIn();
		}
		try {
			$token = $this->account->createToken($uid);
		} catch (TooManyTokensException) {
			return self::answer(['message' => $this->account->tooManyTokens(), 'status' => $this->account->status($uid)], Http::STATUS_CONFLICT);
		}
		return self::answer(['token' => $token, 'status' => $this->account->status($uid)]);
	}

	#[NoAdminRequired]
	#[UserRateLimit(limit: 30, period: 300)]
	#[ApiRoute(verb: 'PUT', url: '/settings/token/{id}', requirements: ['id' => '\d+'])]
	public function renameToken(int $id, mixed $name = null): DataResponse {
		$uid = $this->uid();
		if ($uid === null) {
			return self::notSignedIn();
		}
		try {
			$renamed = $this->account->renameToken($uid, $id, $name);
		} catch (InvalidArgumentException) {
			return self::answer(['message' => $this->account->invalidName()], Http::STATUS_BAD_REQUEST);
		}
		return self::answer(['status' => $this->account->status($uid)], $renamed ? Http::STATUS_OK : Http::STATUS_NOT_FOUND);
	}

	#[NoAdminRequired]
	#[ApiRoute(verb: 'DELETE', url: '/settings/token/{id}', requirements: ['id' => '\d+'])]
	public function revokeToken(int $id): DataResponse {
		$uid = $this->uid();
		if ($uid === null) {
			return self::notSignedIn();
		}
		$revoked = $this->account->revokeToken($uid, $id);
		return self::answer(['status' => $this->account->status($uid)], $revoked ? Http::STATUS_OK : Http::STATUS_NOT_FOUND);
	}

	#[NoAdminRequired]
	#[PasswordConfirmationRequired]
	#[UserRateLimit(limit: 5, period: 300)]
	#[ApiRoute(verb: 'POST', url: '/settings/ai-data/delete')]
	public function removeAiData(): DataResponse {
		$uid = $this->uid();
		if ($uid === null) {
			return self::notSignedIn();
		}
		$removed = $this->account->removeAiData($uid);
		return self::answer(['message' => $removed['message'], 'status' => $this->account->status($uid)]);
	}

	private function uid(): ?string {
		return $this->userSession->getUser()?->getUID();
	}

	/** @param Http::STATUS_* $status */
	private static function answer(array $data, int $status = Http::STATUS_OK): DataResponse {
		$response = new DataResponse($data, $status);
		// the token must not end up in a cache (Nextcloud's default today - set explicitly so it cannot get lost)
		$response->addHeader('Cache-Control', self::NO_CACHE);
		return $response;
	}

	private static function notSignedIn(): DataResponse {
		return new DataResponse([], Http::STATUS_UNAUTHORIZED);
	}
}
