<?php

declare(strict_types=1);

namespace OCA\Medientagger\Migration;

use Closure;
use OCA\Medientagger\Db\DescriptionMapper;
use OCP\DB\ISchemaWrapper;
use OCP\DB\Types;
use OCP\Migration\IOutput;
use OCP\Migration\SimpleMigrationStep;

/**
 * Where a description comes from (1.0.0): 'ai' (written by the models) or 'manual' (written by the user in the desktop
 * app), like the source of a tag. Existing rows were all written by the models and get 'ai' from the default.
 */
final class Version000006Date20261218000000 extends SimpleMigrationStep {
	#[\Override]
	public function changeSchema(IOutput $output, Closure $schemaClosure, array $options): ?ISchemaWrapper {
		/** @var ISchemaWrapper $schema */
		$schema = $schemaClosure();
		if (!$schema->hasTable(DescriptionMapper::TABLE)) {
			return null;
		}
		$table = $schema->getTable(DescriptionMapper::TABLE);
		if ($table->hasColumn('source')) {
			return null;
		}
		$table->addColumn('source', Types::STRING, ['notnull' => true, 'length' => 16, 'default' => DescriptionMapper::SOURCE_AI]);
		return $schema;
	}
}
