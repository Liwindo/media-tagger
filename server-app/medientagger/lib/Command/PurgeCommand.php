<?php

declare(strict_types=1);

namespace OCA\Medientagger\Command;

use OCA\Medientagger\Db\DescriptionMapper;
use OCA\Medientagger\Db\TagMapper;
use OCA\Medientagger\Db\TextMapper;
use OCA\Medientagger\Db\TokenMapper;
use OCA\Medientagger\Service\CleanupService;
use Symfony\Component\Console\Command\Command;
use Symfony\Component\Console\Input\InputInterface;
use Symfony\Component\Console\Input\InputOption;
use Symfony\Component\Console\Output\OutputInterface;

/**
 * occ medientagger:purge --user=<uid> --force   delete all tags, descriptions, texts from images + tokens of one user
 * occ medientagger:purge --all --force          delete ALL tags, descriptions, texts from images and tokens (e.g. before
 *                                           uninstalling)
 * occ medientagger:purge --orphans              remove tags, descriptions and texts of permanently deleted files now
 *                                           (otherwise done daily by a background job)
 */
final class PurgeCommand extends Command {
	public function __construct(
		private TagMapper $tags,
		private TokenMapper $tokens,
		private CleanupService $cleanup,
		private TextMapper $texts,
		private DescriptionMapper $descriptions,
	) {
		parent::__construct();
	}

	#[\Override]
	protected function configure(): void {
		$this->setName('medientagger:purge')
			->setDescription('Delete private tags, descriptions and texts from images (one user, all users, or those of deleted files)')
			->addOption('user', null, InputOption::VALUE_REQUIRED, 'Delete all tags, descriptions, texts from images and tokens of this user')
			->addOption('all', null, InputOption::VALUE_NONE, 'Delete ALL tags, descriptions, texts from images and tokens of all users')
			->addOption('orphans', null, InputOption::VALUE_NONE, 'Delete tags, descriptions and texts from images of files that no longer exist')
			->addOption('force', null, InputOption::VALUE_NONE, 'Required for --user and --all');
	}

	#[\Override]
	protected function execute(InputInterface $input, OutputInterface $output): int {
		$user = $input->getOption('user');
		$all = (bool)$input->getOption('all');
		$orphans = (bool)$input->getOption('orphans');
		$force = (bool)$input->getOption('force');

		if ((int)($user !== null) + (int)$all + (int)$orphans !== 1) {
			$output->writeln('<error>Use exactly one of --user, --all or --orphans</error>');
			return 1;
		}
		if ($orphans) {
			$output->writeln('Removed tags, descriptions and texts of deleted files: ' . $this->cleanup->removeOrphans());
			return 0;
		}
		if (!$force) {
			$output->writeln('<error>This deletes tags permanently. Add --force to confirm.</error>');
			return 1;
		}
		if ($all) {
			$output->writeln('Removed tags: ' . $this->tags->deleteAll() . ', descriptions: ' . $this->descriptions->deleteAll()
				. ', texts: ' . $this->texts->deleteAll() . ', tokens: ' . $this->tokens->deleteAll());
			return 0;
		}
		$uid = (string)$user;
		$output->writeln('Removed tags: ' . $this->tags->deleteAllForUser($uid) . ', descriptions: '
			. $this->descriptions->deleteAllForUser($uid) . ', texts: ' . $this->texts->deleteAllForUser($uid)
			. ', tokens: ' . $this->tokens->deleteForUser($uid));
		return 0;
	}
}
