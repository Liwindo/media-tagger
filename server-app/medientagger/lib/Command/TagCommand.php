<?php

declare(strict_types=1);

namespace OCA\Medientagger\Command;

use InvalidArgumentException;
use OCA\Medientagger\Db\TagMapper;
use OCA\Medientagger\Service\TagValidator;
use OCP\AppFramework\Utility\ITimeFactory;
use OCP\Files\File;
use OCP\Files\InvalidPathException;
use OCP\Files\IRootFolder;
use OCP\Files\NotFoundException;
use OCP\Files\NotPermittedException;
use OCP\IUserManager;
use Symfony\Component\Console\Command\Command;
use Symfony\Component\Console\Input\InputArgument;
use Symfony\Component\Console\Input\InputInterface;
use Symfony\Component\Console\Input\InputOption;
use Symfony\Component\Console\Output\OutputInterface;

/**
 * Admin CLI for testing: add, remove or list private tags of one file.
 *
 *   occ medientagger:tag <user> <path> <tag>...           add tags (source=manual)
 *   occ medientagger:tag <user> <path> <tag>... --remove  remove tags
 *   occ medientagger:tag <user> <path> --list             list tags
 *
 * <path> is relative to the user's files root, e.g. "/Photos/x.jpg".
 */
final class TagCommand extends Command {
	public function __construct(
		private TagMapper $mapper,
		private IRootFolder $rootFolder,
		private IUserManager $userManager,
		private ITimeFactory $time,
	) {
		parent::__construct();
	}

	#[\Override]
	protected function configure(): void {
		$this->setName('medientagger:tag')
			->setDescription('Add, remove or list private tags of a file')
			->addArgument('user', InputArgument::REQUIRED, 'User id')
			->addArgument('path', InputArgument::REQUIRED, 'Path relative to the user\'s files, e.g. /Photos/x.jpg')
			->addArgument('tags', InputArgument::IS_ARRAY | InputArgument::OPTIONAL, 'Tags')
			->addOption('remove', null, InputOption::VALUE_NONE, 'Remove the given tags instead of adding')
			->addOption('list', null, InputOption::VALUE_NONE, 'List the file\'s tags');
	}

	#[\Override]
	protected function execute(InputInterface $input, OutputInterface $output): int {
		$uid = (string)$input->getArgument('user');
		if ($this->userManager->get($uid) === null) {
			$output->writeln('<error>Unknown user</error>');
			return 1;
		}
		try {
			$node = $this->rootFolder->getUserFolder($uid)->get((string)$input->getArgument('path'));
		} catch (NotFoundException|NotPermittedException|InvalidPathException) {
			$output->writeln('<error>File not found for this user</error>');
			return 1;
		}
		// like the API and the sidebar: tags belong to files only
		if (!($node instanceof File)) {
			$output->writeln('<error>Not a file</error>');
			return 1;
		}
		$fileId = $node->getId();

		if ((bool)$input->getOption('list')) {
			$tags = $this->mapper->getTagsForFiles($uid, [$fileId])[$fileId] ?? [];
			$output->writeln("fileId $fileId: " . ($tags === [] ? '(no tags)' : implode(', ', $tags)));
			return 0;
		}

		/** @var list<string> $rawTags */
		$rawTags = (array)$input->getArgument('tags');
		if ($rawTags === []) {
			$output->writeln('<error>No tags given</error>');
			return 1;
		}
		$remove = (bool)$input->getOption('remove');
		foreach ($rawTags as $raw) {
			try {
				[$tag, $tagLc] = TagValidator::normalizeTag($raw);
			} catch (InvalidArgumentException) {
				$output->writeln('<error>Invalid tag: ' . $raw . '</error>');
				return 1;
			}
			if ($remove) {
				$n = $this->mapper->removeTag($uid, $fileId, $tagLc);
				$output->writeln(($n > 0 ? 'removed: ' : 'not present: ') . $tag);
			} else {
				$added = $this->mapper->addTag($uid, $fileId, $tag, $tagLc, TagMapper::SOURCE_MANUAL, $this->time->getTime());
				$output->writeln(($added ? 'added: ' : 'already present: ') . $tag);
			}
		}
		return 0;
	}
}
