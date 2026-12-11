<?php

declare(strict_types=1);

namespace OCA\Medientagger\Service;

use OCA\Medientagger\Db\DescriptionMapper;
use OCP\AppFramework\Utility\ITimeFactory;
use OCP\Files\IRootFolder;

/**
 * Private descriptions behind the API (0.6.0): one sentence per file about what the image shows. Same input, checks
 * and limits as the image texts (TextService), stored by DescriptionMapper.
 *
 * @psalm-suppress ClassMustBeFinal Not final: mocked in unit tests.
 */
class DescriptionService extends TextService {
	protected const string FIELD = 'descriptions';

	public function __construct(DescriptionMapper $mapper, IRootFolder $rootFolder, ITimeFactory $time) {
		parent::__construct($mapper, $rootFolder, $time);
	}
}
