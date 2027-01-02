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
use OCP\ISession;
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
 *  - A session signed in with an app password (a desktop or mobile client) changes nothing here (403 with the reason), as
 *    with Nextcloud's own app passwords: Nextcloud skips the password confirmation in some setups (single sign-on,
 *    backends that cannot confirm a password), and a token created that way would outlive the revoked app password.
 *  - The plain token is in the answer to createToken() only - once. No route returns it or its hash afterwards
 *    (see AccountService and TokenSecrecyTest); answers are not cached.
 */
final class SettingsController extends OCSController {
	public const string NO_CACHE = 'no-cache, no-store, must-revalidate';

	public function __construct(
		IRequest $request,
		private AccountService $account,
		private IUserSession $userSession,
		private ISession $session,
	) {
		parent::__construct(Application::APP_ID, $request);
	}

	/** @return DataResponse<Http::STATUS_*, array, array<string, mixed>> */
	#[NoAdminRequired]
	#[PasswordConfirmationRequired]
	#[UserRateLimit(limit: 5, period: 300)]
	#[ApiRoute(verb: 'POST', url: '/settings/token')]
	public function createToken(): DataResponse {
		$uid = $this->uid();
		if ($uid === null) {
			return self::notSignedIn();
		}
		if ($this->signedInWithAppPassword()) {
			return $this->appPasswordRefused();
		}
		try {
			$token = $this->account->createToken($uid);
		} catch (TooManyTokensException) {
			return self::answer(['message' => $this->account->tooManyTokens(), 'status' => $this->account->status($uid)], Http::STATUS_CONFLICT);
		}
		return self::answer(['token' => $token, 'status' => $this->account->status($uid)]);
	}

	/** @return DataResponse<Http::STATUS_*, array, array<string, mixed>> */
	#[NoAdminRequired]
	#[UserRateLimit(limit: 30, period: 300)]
	#[ApiRoute(verb: 'PUT', url: '/settings/token/{id}', requirements: ['id' => '\d+'])]
	public function renameToken(int $id, mixed $name = null): DataResponse {
		$uid = $this->uid();
		if ($uid === null) {
			return self::notSignedIn();
		}
		if ($this->signedInWithAppPassword()) {
			return $this->appPasswordRefused();
		}
		try {
			$renamed = $this->account->renameToken($uid, $id, $name);
		} catch (InvalidArgumentException) {
			return self::answer(['message' => $this->account->invalidName()], Http::STATUS_BAD_REQUEST);
		}
		return self::answer(['status' => $this->account->status($uid)], $renamed ? Http::STATUS_OK : Http::STATUS_NOT_FOUND);
	}

	/** @return DataResponse<Http::STATUS_*, array, array<string, mixed>> */
	#[NoAdminRequired]
	#[ApiRoute(verb: 'DELETE', url: '/settings/token/{id}', requirements: ['id' => '\d+'])]
	public function revokeToken(int $id): DataResponse {
		$uid = $this->uid();
		if ($uid === null) {
			return self::notSignedIn();
		}
		if ($this->signedInWithAppPassword()) {
			return $this->appPasswordRefused();
		}
		$revoked = $this->account->revokeToken($uid, $id);
		return self::answer(['status' => $this->account->status($uid)], $revoked ? Http::STATUS_OK : Http::STATUS_NOT_FOUND);
	}

	/** @return DataResponse<Http::STATUS_*, array, array<string, mixed>> */
	#[NoAdminRequired]
	#[PasswordConfirmationRequired]
	#[UserRateLimit(limit: 5, period: 300)]
	#[ApiRoute(verb: 'POST', url: '/settings/ai-data/delete')]
	public function removeAiData(): DataResponse {
		$uid = $this->uid();
		if ($uid === null) {
			return self::notSignedIn();
		}
		if ($this->signedInWithAppPassword()) {
			return $this->appPasswordRefused();
		}
		$removed = $this->account->removeAiData($uid);
		return self::answer(['message' => $removed['message'], 'status' => $this->account->status($uid)]);
	}

	private function uid(): ?string {
		return $this->userSession->getUser()?->getUID();
	}

	private function signedInWithAppPassword(): bool {
		return $this->session->exists('app_password');
	}

	/**
	 * @param Http::STATUS_* $status
	 * @return DataResponse<Http::STATUS_*, array, array<string, mixed>>
	 */
	private static function answer(array $data, int $status = Http::STATUS_OK): DataResponse {
		$response = new DataResponse($data, $status);
		// the token must not end up in a cache (Nextcloud's default today - set explicitly so it cannot get lost)
		$response->addHeader('Cache-Control', self::NO_CACHE);
		return $response;
	}

	/** @return DataResponse<Http::STATUS_*, array, array<string, mixed>> */
	private static function notSignedIn(): DataResponse {
		return new DataResponse([], Http::STATUS_UNAUTHORIZED);
	}

	/**
	 * With a reason: the page shows it instead of asking for the password (Nextcloud's own 403 carries none).
	 *
	 * @return DataResponse<Http::STATUS_*, array, array<string, mixed>>
	 */
	private function appPasswordRefused(): DataResponse {
		return self::answer(['message' => $this->account->appPasswordRefused()], Http::STATUS_FORBIDDEN);
	}
}
