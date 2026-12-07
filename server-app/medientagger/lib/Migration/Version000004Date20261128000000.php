<?php

declare(strict_types=1);

namespace OCA\Medientagger\Migration;

use Closure;
use OCA\Medientagger\Db\TagMapper;
use OCA\Medientagger\Db\TokenMapper;
use OCP\DB\ISchemaWrapper;
use OCP\DB\Types;
use OCP\Migration\IOutput;
use OCP\Migration\SimpleMigrationStep;

/**
 * One token per device instead of one per user: the unique index on the user goes, every token gets a name (set by
 * the desktop app or the user) and the time its device last uploaded AI data. Existing tokens stay valid.
 */
final class Version000004Date20261128000000 extends SimpleMigrationStep {
	public const string OLD_USER_INDEX = 'medientagger_tok_user';
	public const string USER_INDEX = 'medientagger_tok_uid';

	public function __construct(
		private TokenMapper $tokens,
		private TagMapper $tags,
	) {
	}

	#[\Override]
	public function changeSchema(IOutput $output, Closure $schemaClosure, array $options): ?ISchemaWrapper {
		/** @var ISchemaWrapper $schema */
		$schema = $schemaClosure();
		if (!$schema->hasTable(TokenMapper::TABLE)) {
			return null;
		}
		$table = $schema->getTable(TokenMapper::TABLE);
		$changed = false;
		if ($table->hasIndex(self::OLD_USER_INDEX)) {
			$table->dropIndex(self::OLD_USER_INDEX);
			$changed = true;
		}
		if (!$table->hasIndex(self::USER_INDEX)) {
			$table->addIndex(['user_id'], self::USER_INDEX);
			$changed = true;
		}
		if (!$table->hasColumn('name')) {
			$table->addColumn('name', Types::STRING, ['notnull' => false, 'length' => 64]);
			$changed = true;
		}
		if (!$table->hasColumn('last_ai_upload_at')) {
			$table->addColumn('last_ai_upload_at', Types::BIGINT, ['notnull' => false, 'unsigned' => true]);
			$changed = true;
		}
		return $changed ? $schema : null;
	}

	#[\Override]
	public function postSchemaChange(IOutput $output, Closure $schemaClosure, array $options): void {
		$marked = $this->tokens->markEarlierAiUploads($this->tags->userIdsWithAiTags());
		if ($marked > 0) {
			$output->info("Media Tagger: $marked existing token(s) marked as uploading AI tags");
		}
	}
}
