<?php

declare(strict_types=1);

namespace OCA\Medientagger\Command;

use OCA\Medientagger\Service\TokenService;
use OCA\Medientagger\Service\TooManyTokensException;
use OCP\IUserManager;
use Symfony\Component\Console\Command\Command;
use Symfony\Component\Console\Input\InputArgument;
use Symfony\Component\Console\Input\InputInterface;
use Symfony\Component\Console\Input\InputOption;
use Symfony\Component\Console\Output\OutputInterface;

/**
 * occ medientagger:token <user> --list           lists the user's tokens (one per PC: id, name, times - never a token)
 * occ medientagger:token <user> --create         creates another token for the user and prints it ONCE
 * occ medientagger:token <user> --revoke=<id>    revokes one token
 * occ medientagger:token <user> --revoke-all     revokes all tokens of the user
 *
 * Every user can also manage the own tokens in the personal settings (SettingsController: creating needs a recent
 * password confirmation, a token is shown once, and no route ever returns it or its hash). This command stays for
 * admins, e.g. for a user who cannot use the web settings.
 */
final class TokenCommand extends Command {
	public function __construct(
		private TokenService $tokens,
		private IUserManager $userManager,
	) {
		parent::__construct();
	}

	#[\Override]
	protected function configure(): void {
		$this->setName('medientagger:token')
			->setDescription('List, create or revoke the tokens of a user for the Media Tagger Windows app (one per PC)')
			->addArgument('user', InputArgument::REQUIRED, 'User id')
			->addOption('list', null, InputOption::VALUE_NONE, 'List the tokens (id, name, created, last used, last AI upload)')
			->addOption('create', null, InputOption::VALUE_NONE, 'Create another token (the other ones stay valid)')
			->addOption('revoke', null, InputOption::VALUE_REQUIRED, 'Revoke the token with this id (see --list)')
			->addOption('revoke-all', null, InputOption::VALUE_NONE, 'Revoke all tokens of the user');
	}

	#[\Override]
	protected function execute(InputInterface $input, OutputInterface $output): int {
		$uid = (string)$input->getArgument('user');
		$list = (bool)$input->getOption('list');
		$create = (bool)$input->getOption('create');
		$revoke = $input->getOption('revoke');
		$revokeAll = (bool)$input->getOption('revoke-all');
		if (count(array_filter([$list, $create, $revoke !== null, $revokeAll])) !== 1) {
			$output->writeln('<error>Use exactly one of --list, --create, --revoke=<id> or --revoke-all</error>');
			return 1;
		}
		if ($revoke !== null && preg_match('/^[1-9][0-9]{0,18}$/', (string)$revoke) !== 1) {
			$output->writeln('<error>--revoke needs the id of a token (see --list)</error>');
			return 1;
		}
		$user = $this->userManager->get($uid);
		if ($user === null || !$user->isEnabled()) {
			$output->writeln('<error>Unknown or disabled user</error>');
			return 1;
		}
		if ($list) {
			$devices = $this->tokens->devices($uid);
			if ($devices === []) {
				$output->writeln('User has no token.');
			}
			foreach ($devices as $d) {
				$output->writeln(sprintf('%d  %s  created %s, last used %s, last AI upload %s', $d['id'],
					$d['name'] ?? '(no name yet)', self::time($d['created_at']), self::time($d['last_used_at']),
					self::time($d['last_ai_upload_at'])), OutputInterface::OUTPUT_PLAIN);
			}
			return 0;
		}
		if ($revoke !== null) {
			if (!$this->tokens->revoke($uid, (int)$revoke)) {
				$output->writeln('<error>The user has no token with this id</error>');
				return 1;
			}
			$output->writeln('Token revoked.');
			return 0;
		}
		if ($revokeAll) {
			$n = $this->tokens->revokeAll($uid);
			$output->writeln($n === 0 ? 'User had no token.' : "$n token(s) revoked.");
			return 0;
		}
		try {
			$token = $this->tokens->create($uid);
		} catch (TooManyTokensException) {
			$output->writeln('<error>The user already has ' . TokenService::MAX_TOKENS . ' tokens - revoke one first</error>');
			return 1;
		}
		$output->writeln('New token (shown only once; the user\'s other tokens stay valid):');
		$output->writeln('');
		$output->writeln($token, OutputInterface::OUTPUT_RAW);
		$output->writeln('');
		$output->writeln('Paste it into the Media Tagger Windows app on that PC: Settings > Nextcloud > Token (German: Einstellungen > Nextcloud > Token).');
		return 0;
	}

	private static function time(?int $timestamp): string {
		return $timestamp === null ? '-' : gmdate('Y-m-d H:i', $timestamp) . ' UTC';
	}
}
